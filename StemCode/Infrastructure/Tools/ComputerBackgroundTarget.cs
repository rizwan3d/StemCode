using System.Diagnostics;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

// A single recent, consented tree is bound to its originating session, process and application.
// No arbitrary background window discovery or global input is permitted.
internal sealed record ComputerBackgroundTarget(string SessionId, string WindowId, string Application, string Title,
    int Width, int Height, long ProcessStartTicks, DateTimeOffset Expires, IReadOnlyList<ComputerElement> Elements)
{
    internal static ComputerBackgroundTarget Create(string sessionId, ComputerDesktopResult result, DateTimeOffset now)
        => new(sessionId, result.WindowId, result.Application, result.WindowTitle, result.Width, result.Height,
            ProcessStart(result.WindowId), now.AddMinutes(2), result.Elements ?? []);

    internal ComputerElement Resolve(ComputerDesktopRequest request, DateTimeOffset now)
    {
        if (request.SessionId != SessionId || request.WindowId != WindowId || now >= Expires ||
            ProcessStart(WindowId) != ProcessStartTicks)
            throw new InvalidOperationException("Background target expired or changed. Approve a fresh foreground accessibility tree.");
        ComputerElement[] matches = Elements.Where(e => e.Id == request.ElementId && e.Name == request.ElementName &&
            e.Role == request.ElementRole && e.Clickable && e.NativePath is not null).ToArray();
        if (matches.Length != 1 || !IsButton(matches[0].Role))
            throw new InvalidOperationException("Background invocation requires an exact, enabled button from the approved tree.");
        return matches[0];
    }

    internal static bool IsButton(string role) => role.ToLowerInvariant() is "button" or "push button" or "axbutton";

    internal static long ProcessStart(string windowId)
    {
        if (!int.TryParse(windowId.Split(':')[0], out int pid) || pid <= 0 || pid == Environment.ProcessId)
            throw new InvalidOperationException("Invalid background process identity.");
        using Process process = Process.GetProcessById(pid);
        return process.StartTime.ToUniversalTime().Ticks;
    }

    internal void Verify(ComputerDesktopResult actual)
    {
        if (actual.WindowId != WindowId || actual.Application != Application || actual.WindowTitle != Title ||
            actual.Width != Width || actual.Height != Height || ProcessStart(WindowId) != ProcessStartTicks)
            throw new InvalidOperationException("Background application or window changed. Inspect it again.");
    }
}
