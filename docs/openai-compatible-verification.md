# OpenAI-compatible endpoint verification

Select the OpenAI-compatible provider during onboarding. Enter the API base URL
and key in the provider settings. Leave off the `/models` and `/chat/completions`
suffixes. Keep the exact model ID returned by discovery, including any prefix.
Use placeholder credentials in shared configuration.

## Scope and evidence

This is a configuration recipe, not a completed live compatibility report.
Use a synthetic conversation and record the StemCode commit, protocol, model ID,
date and pass/fail for each item:

- Model discovery and available context-window metadata; missing metadata must
  not be treated as evidence of a particular model capability.
- An invalid API key: preserve useful failure information without logging keys.
- Chat Completions text and streaming text separately. Record whether the client
  requested a stream and received incremental text. The adapter requests streaming
  and accepts an ordinary JSON response if the provider returns one. Report any
  direct endpoint streaming check separately.
- Tool invocation and continuation. Check the tool name and arguments, then
  return a synthetic value using the original call ID. Verify that the next
  assistant message includes that value.
- Responses API separately, only if the selected profile/transport supports it.
  Successful Chat does not establish Responses compatibility.

Run the existing model-client and conversation-client tests without live keys:

```sh
dotnet test StemCode.Tests/StemCode.Tests.csproj --filter "FullyQualifiedName~OpenAiCompatibleModelProviderClientTests|FullyQualifiedName~OpenAiCompatibleConversationProviderClientTests"
```

Use the SDK pinned by `global.json`. Offline handler fixtures test StemCode's
request and parsing behavior, not a real provider's availability or tool support.
Exchange any dedicated test key only through the agreed private channel. Do not
include it in issues, PRs, screenshots, test snapshots or logs. Any later provider
listing remains subject to verified results and maintainer review.
