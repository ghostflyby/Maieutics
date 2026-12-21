import type {
  ChatGptAccountsResponse,
  ChatGptLoginFlowStatus,
  ChatGptLoginStart,
  EndpointProbe,
  ModelDiscoveryGroup,
  ProviderConfigSnapshot,
  ProviderProfileBatchRequest,
  ProviderProfileUpsertRequest,
  ProviderSourceUpsertRequest,
} from "../../maieutics-frontend/frontendProtocol.ts";

/** Host bridge for the shared API & Provider Management view (Web UI and VS Code). */
export interface ApiManagementHost {
  loadConfig(signal?: AbortSignal): Promise<ProviderConfigSnapshot>;
  loadChatGpt(signal?: AbortSignal): Promise<ChatGptAccountsResponse>;
  upsertSource(
    sourceId: string,
    request: ProviderSourceUpsertRequest,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot>;
  deleteSource(
    sourceId: string,
    deleteProfiles: boolean,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot>;
  upsertProfile(
    profileId: string,
    request: ProviderProfileUpsertRequest,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot>;
  batchUpdateProfiles(
    request: ProviderProfileBatchRequest,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot>;
  deleteProfile(
    profileId: string,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot>;
  setDefaultProfile(
    profileId: string,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot>;
  discoverModels(
    sourceId: string,
    signal?: AbortSignal,
  ): Promise<readonly ModelDiscoveryGroup[]>;
  probeEndpoint(
    sourceId: string,
    model?: string,
    signal?: AbortSignal,
  ): Promise<EndpointProbe>;
  startChatGptLogin(
    mode: "pkce" | "device",
    account?: string,
    signal?: AbortSignal,
  ): Promise<ChatGptLoginStart>;
  pollChatGptLogin(
    flowId: string,
    signal?: AbortSignal,
  ): Promise<ChatGptLoginFlowStatus>;
  submitChatGptCallback(
    flowId: string,
    callbackUrl: string,
    signal?: AbortSignal,
  ): Promise<ChatGptLoginFlowStatus>;
  cancelChatGptLogin(flowId: string, signal?: AbortSignal): Promise<void>;
  logoutChatGpt(account: string, signal?: AbortSignal): Promise<void>;
  openExternal(url: string): Promise<void> | void;
  copyText?(text: string): Promise<void> | void;
  confirm?(message: string, confirmLabel?: string): Promise<boolean> | boolean;
  onChanged?(): void;
}
