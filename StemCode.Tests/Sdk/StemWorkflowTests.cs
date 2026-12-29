using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using FluentAssertions;
using StemCode.Sdk;
using StemCode.Sdk.Workflows;

namespace StemCode.Tests.Sdk;

public sealed class StemWorkflowTests
{
    [Fact]
    public async Task SequentialAndParallelAgents_Should_FanOutAndJoin()
    {
        FakeProviderClient provider = new(request => "done:" + FakeProviderClient.LastUserText(request).Split('\n')[0]);
        StemCodeClientBuilder builder = SdkTestHarness.CreateBuilder(provider);
        StemExecutor planner = StemExecutor.FromAgent(builder.BuildAgent("planner"));
        StemExecutor backend = StemExecutor.FromAgent(builder.BuildAgent("backend"), promptTemplate: plan => "backend for " + plan);
        StemExecutor frontend = StemExecutor.FromAgent(builder.BuildAgent("frontend"), promptTemplate: plan => "frontend for " + plan);
        StemExecutor tests = StemExecutor.FromAgent(builder.BuildAgent("tests"), promptTemplate: plan => "tests for " + plan);
        StemExecutor reviewer = StemExecutor.Create<string, string>("reviewer", combined => combined);
        ConcurrentBag<(string Id, int Superstep)> started = [];

        StemWorkflow workflow = new StemWorkflowBuilder("feature")
            .AddExecutor(planner)
            .AddParallel(backend, frontend, tests)
            .AddExecutor(reviewer)
            .Build();
        StemWorkflowRunResult result = await workflow.RunAsync("todo app", new StemWorkflowRunOptions
        {
            OnEvent = e =>
            {
                if (e.Kind == StemWorkflowEventKind.ExecutorStarted)
                {
                    started.Add((e.ExecutorId!, e.Superstep));
                }
            }
        });

        result.Status.Should().Be(StemWorkflowRunStatus.Completed);
        string review = result.GetOutput<string>();
        review.Should().Contain("## backend\ndone:backend for done:todo app");
        review.Should().Contain("## frontend\ndone:frontend for done:todo app");
        review.IndexOf("## backend", StringComparison.Ordinal).Should().BeLessThan(review.IndexOf("## tests", StringComparison.Ordinal));
        started.Where(s => s.Id is "backend" or "frontend" or "tests").Select(s => s.Superstep).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task ConditionalEdges_Should_LoopUntilDone()
    {
        StemExecutor<int, int> increment = StemExecutor.Create<int, int>("increment", value => value + 1);
        StemExecutor<int, string> finish = StemExecutor.Create<int, string>("finish", value => $"reached {value}");

        StemWorkflow workflow = new StemWorkflowBuilder("loop")
            .SetStart(increment)
            .AddEdge<int>(increment, increment, value => value < 5)
            .AddEdge<int>(increment, finish, value => value >= 5)
            .Build();

        StemWorkflowRunResult result = await workflow.RunAsync(0);

        result.GetOutput<string>().Should().Be("reached 5");
        result.Checkpoint.Superstep.Should().Be(6);
    }

    [Fact]
    public void Edges_Should_RejectMismatchedTypes()
    {
        StemExecutor<int, int> number = StemExecutor.Create<int, int>("number", value => value);
        StemExecutor<string, string> text = StemExecutor.Create<string, string>("text", value => value);
        StemExecutor<int, int> other = StemExecutor.Create<int, int>("other", value => value);

        Action edge = () => new StemWorkflowBuilder().AddEdge(number, text);
        Action fanIn = () => new StemWorkflowBuilder().AddFanIn([number, other], StemExecutor.Create<int, int>("sum", v => v));
        Action duplicate = () => new StemWorkflowBuilder().AddExecutor(number).AddExecutor(StemExecutor.Create<int, int>("number", v => v));

        edge.Should().Throw<InvalidOperationException>().WithMessage("*produces Int32*accepts String*");
        fanIn.Should().Throw<InvalidOperationException>().WithMessage("*cannot receive a fan-in*");
        duplicate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task TypedJoin_Should_ReceiveAllBranchOutputsInOrder()
    {
        StemExecutor<int, int> start = StemExecutor.Create<int, int>("start", value => value);
        StemExecutor<int, int> doubled = StemExecutor.Create<int, int>("double", value => value * 2);
        StemExecutor<int, int> squared = StemExecutor.Create<int, int>("square", value => value * value);
        StemJoinExecutor<int, string> join = StemExecutor.Join<int, string>(
            "join",
            (values, _, _) => ValueTask.FromResult(string.Join(",", values)));

        StemWorkflow workflow = new StemWorkflowBuilder("join")
            .AddExecutor(start)
            .AddParallel(doubled, squared)
            .AddExecutor(join)
            .Build();

        (await workflow.RunAsync(3)).GetOutput<string>().Should().Be("6,9");
    }

    [Fact]
    public async Task FailedStep_Should_BeRetriedFromItsCheckpoint()
    {
        int attempts = 0;
        StemExecutor<string, string> first = StemExecutor.Create<string, string>("first", value => value + ">first");
        StemExecutor<string, string> flaky = StemExecutor.Create<string, string>("flaky", value =>
            ++attempts == 1 ? throw new InvalidOperationException("transient") : value + ">flaky");
        StemWorkflow workflow = new StemWorkflowBuilder("retry").AddExecutor(first).AddExecutor(flaky).Build();

        StemWorkflowException failure = (await FluentActions
                .Awaiting(() => workflow.RunAsync("in"))
                .Should().ThrowAsync<StemWorkflowException>())
            .Which;
        StemWorkflowRunResult result = await workflow.ResumeAsync(failure.Checkpoint);

        failure.ExecutorId.Should().Be("flaky");
        failure.Checkpoint.Superstep.Should().Be(1);
        result.GetOutput<string>().Should().Be("in>first>flaky");
    }

    [Fact]
    public async Task Suspension_Should_ResumeFromSerializedCheckpointWithAnswers()
    {
        InMemoryStemWorkflowCheckpointStore store = new();
        StemExecutor<string, string> draft = StemExecutor.Create<string, string>("draft", (value, context, _) =>
        {
            context.SharedState["draftedBy"] = "bot";
            return ValueTask.FromResult("draft of " + value);
        });
        StemExecutor<string, string> approve = StemExecutor.Create<string, string>("approve", (value, context, _) =>
        {
            string answer = context.RequestInput("approval", "Approve " + value + "?");
            return ValueTask.FromResult($"{value} [{answer}, drafted by {context.SharedState["draftedBy"]}]");
        });
        StemWorkflow workflow = new StemWorkflowBuilder("review").AddExecutor(draft).AddExecutor(approve).Build();

        StemWorkflowRunResult suspended = await workflow.RunAsync("spec", new StemWorkflowRunOptions { CheckpointStore = store });

        suspended.Status.Should().Be(StemWorkflowRunStatus.Suspended);
        suspended.PendingRequests.Should().ContainSingle().Which.Should().Be(
            new StemWorkflowInputRequest("approval", "approve", "Approve draft of spec?"));
        suspended.Checkpoint.IsSuspended.Should().BeTrue();
        (await store.ListAsync(suspended.RunId)).Should().Contain(suspended.Checkpoint.CheckpointId);

        // A fresh workflow instance (as after a process restart) resumes from the store.
        StemWorkflow restarted = new StemWorkflowBuilder("review").AddExecutor(draft).AddExecutor(approve).Build();
        string serialized = (await store.LoadAsync(suspended.RunId, suspended.Checkpoint.CheckpointId))!;
        StemWorkflowCheckpoint loaded = restarted.DeserializeCheckpoint(serialized);
        loaded.Data.SharedState["draftedBy"].Should().Be("bot");
        StemWorkflowRunResult missingAnswer = await restarted.ResumeAsync(suspended.RunId, suspended.Checkpoint.CheckpointId, store);
        missingAnswer.Status.Should().Be(StemWorkflowRunStatus.Suspended);

        StemWorkflowRunResult completed = await restarted.ResumeAsync(
            loaded,
            new Dictionary<string, string> { ["approval"] = "approved" });

        completed.Status.Should().Be(StemWorkflowRunStatus.Completed);
        completed.GetOutput<string>().Should().Be("draft of spec [approved, drafted by bot]");
    }

    [Fact]
    public async Task Checkpoints_Should_SerializeCustomTypes_WithJsonOptions()
    {
        StemExecutor<Order, Order> price = StemExecutor.Create<Order, Order>("price", order => order with { Total = order.Quantity * 3 });
        StemExecutor<Order, string> confirm = StemExecutor.Create<Order, string>("confirm", (order, context, _) =>
            ValueTask.FromResult($"{order.Quantity} for {order.Total}: {context.RequestInput("ok")}"));

        StemWorkflow withoutOptions = new StemWorkflowBuilder("orders").AddExecutor(price).AddExecutor(confirm).Build();
        Func<Task> act = () => withoutOptions.RunAsync(new Order(2, 0), new StemWorkflowRunOptions { CheckpointStore = new InMemoryStemWorkflowCheckpointStore() });
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*WithJsonOptions*");

        StemWorkflow workflow = new StemWorkflowBuilder("orders")
            .AddExecutor(price)
            .AddExecutor(confirm)
            .WithJsonOptions(WorkflowTestJsonContext.Default.Options)
            .Build();
        StemWorkflowRunResult suspended = await workflow.RunAsync(new Order(2, 0));
        StemWorkflowCheckpoint restored = workflow.DeserializeCheckpoint(workflow.SerializeCheckpoint(suspended.Checkpoint));
        StemWorkflowRunResult done = await workflow.ResumeAsync(restored, new Dictionary<string, string> { ["ok"] = "yes" });

        done.GetOutput<string>().Should().Be("2 for 6: yes");
    }
}

public sealed record Order(int Quantity, int Total);

[JsonSerializable(typeof(Order))]
internal sealed partial class WorkflowTestJsonContext : JsonSerializerContext;
