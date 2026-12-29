import { ensureLoaded, invoke } from "./host";
import type { AgentProfileInfo, AvailableModel, OpenAiTransport } from "./models";

/** Built-in agent profiles, plus the workspace's custom profiles when `workspaceRoot` is given. */
export function listAgentProfiles(workspaceRoot?: string): Promise<AgentProfileInfo[]> {
  return invoke("profiles.list", { workspaceRoot });
}

/** Models a provider offers (`provider` such as `openai`, `anthropic`, `openrouter`, `ollama`). */
export function listModels(options: {
  provider: string;
  apiKey: string;
  baseUrl?: string;
  openAiTransport?: OpenAiTransport;
}): Promise<AvailableModel[]> {
  return invoke("models.list", {
    providerKind: options.provider,
    apiKey: options.apiKey,
    baseUrl: options.baseUrl,
    openAiTransport: options.openAiTransport,
  });
}

/** Every build tool name, as reported by the loaded runtime. */
export async function listBuildTools(): Promise<string[]> {
  return (await ensureLoaded()).buildTools;
}
