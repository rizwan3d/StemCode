# OpenAI-compatible endpoint verification

Select the existing OpenAI-compatible provider during onboarding and enter the
base URL and credential in the normal provider settings. No dedicated provider
implementation is required. For [A2Agent](https://a2agent.me/), the Chat-compatible
base URL is `https://api.a2agent.me/v1`. Use placeholder credentials in shared
configuration and retain the endpoint's exact model IDs.

## Scope and evidence

This is a configuration recipe, not a completed live compatibility report.
Use a synthetic conversation and record the StemCode commit, protocol, model ID,
date and pass/fail for each item:

- Model discovery and available context-window metadata; missing metadata must
  not be treated as evidence of a particular model capability.
- An invalid API key: preserve useful failure information without logging keys.
- Chat Completions text, streaming text, tool invocation and tool-result
  continuation as separate checks.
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
