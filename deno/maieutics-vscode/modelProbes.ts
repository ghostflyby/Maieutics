import * as vscode from "vscode";
import type { FrontendClient } from "./client.ts";
import type { EndpointProbe } from "./protocol.ts";
import type { QuickInputCoordinator } from "./quickInput.ts";

export async function manageModelProbes(
  client: FrontendClient,
  quickInputs: QuickInputCoordinator,
  output: vscode.OutputChannel | undefined,
): Promise<void> {
  const owner = new AbortController();
  const turn = { signal: owner.signal };
  try {
    const action = await quickInputs.pick(
      [
        { label: "Probe a model endpoint", id: "probe" },
        { label: "Inspect cached results", id: "inspect" },
        { label: "Clear cached results", id: "clear" },
      ],
      { title: "Model endpoint probes" },
      undefined,
      turn,
    );
    if (action?.id === "probe") {
      const sources = await client.modelSources(owner.signal);
      if (sources.length === 0) {
        await vscode.window.showInformationMessage("Maieutics: no model sources are configured.");
        return;
      }
      const source = await quickInputs.pick(
        sources.map((id) => ({ id, label: id })),
        { title: "Select a model source to probe" },
        undefined,
        turn,
      );
      if (!source) return;
      const model = await quickInputs.input(
        {
          title: "Model to probe",
          prompt: "Leave empty to use the source's default model.",
        },
        undefined,
        turn,
      );
      if (model === undefined) return;
      const result = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `Probing ${source.label}` },
        () => client.probeModelEndpoint(source.id, model.trim() || undefined, owner.signal),
      );
      output?.appendLine(probeSummary(result));
      output?.show();
    } else if (action?.id === "inspect") {
      const probes = await client.endpointProbes(owner.signal);
      if (probes.length === 0) {
        await vscode.window.showInformationMessage("Maieutics: no cached probe results.");
        return;
      }
      for (const probe of probes) output?.appendLine(probeSummary(probe));
      output?.show();
    } else if (action?.id === "clear") {
      const confirmation = await vscode.window.showWarningMessage(
        "Clear all cached model endpoint probe results?",
        { modal: true },
        "Clear",
      );
      if (confirmation !== "Clear") return;
      await client.clearEndpointProbes(owner.signal);
      await vscode.window.showInformationMessage(
        "Maieutics: cleared model endpoint probe results.",
      );
    }
  } catch (error) {
    if (!(error instanceof DOMException && error.name === "AbortError")) {
      await vscode.window.showErrorMessage(error instanceof Error ? error.message : String(error));
    }
  } finally {
    owner.abort();
  }
}

function probeSummary(probe: EndpointProbe): string {
  const wire = [
    probe.responses && "Responses",
    probe.chatCompletions && "Chat Completions",
    probe.functionCalling && "tools",
    probe.strictSchema && "strict schema",
    probe.applyPatch && "apply_patch",
    probe.imageInput && "images",
    probe.reasoning && "reasoning",
    probe.promptCaching && "prompt caching",
  ].filter(Boolean).join(", ");
  const rejected = probe.negative.length ? ` · Rejected: ${probe.negative.join(", ")}` : "";
  return `${probe.model} · ${probe.probedAt} · ${
    wire || "No supported capabilities confirmed"
  }${rejected}`;
}
