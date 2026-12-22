/// <reference lib="deno.ns" />
import { assert, assertEquals, assertRejects } from "@std/assert";
import { join } from "node:path";

const deno = new URL("../../", import.meta.url);
const retiredPackage =
  /(?:^|[/:])(?:preact(?:-[^/@:]+)?|@preact\/[^/@:]+|maieutics-widgets)(?:\/|@|$)/;
const retiredSource =
  /\/(?:media\/(?:view|widget)Renderer\.js|maieutics-plugin-sdk\/(?:widgets\/|ui\/(?:family|runtime)\.ts))/;

for (
  const entry of [
    "maieutics-vscode/webview/conversation.ts",
    "maieutics-vscode/webview/sessions.ts",
    "maieutics-output-client/mod.ts",
  ]
) {
  Deno.test(`bundled browser graph contains one shared Vue runtime: ${entry}`, async () => {
    const directory = await Deno.makeTempDir();
    try {
      const output = join(directory, "probe.js");
      const command = await new Deno.Command(Deno.execPath(), {
        args: [
          "run",
          "-A",
          "--frozen",
          "--node-modules-dir=auto",
          new URL("vite_bundle.ts", deno).href,
          new URL(entry, deno).href,
          output,
          "--sourcemap",
        ],
        signal: AbortSignal.timeout(30_000),
      }).output();
      assertEquals(command.success, true, new TextDecoder().decode(command.stderr));
      const map = JSON.parse(await Deno.readTextFile(output + ".map")) as { sources: string[] };
      const sources = map.sources.map((source) => source.replaceAll("\\", "/"));
      if (entry !== "maieutics-vscode/webview/sessions.ts") {
        const renderer = sources.filter((source) =>
          source.endsWith("/maieutics-output-client/renderer.js")
        );
        assertEquals(renderer.length, 1, "Browser output must compile the shared renderer source");
      }
      if (entry === "maieutics-vscode/webview/conversation.ts") {
        for (
          const retired of [
            /\/actor-runtime\/binary_graph\.ts$/,
            /\/actor-runtime\/core\/binary_graph\.ts$/,
            /\/maieutics-output-client\/formActor[^/]*\.ts$/,
            /\/maieutics-output-client\/actorForms\.ts$/,
            /\/maieutics-vscode\/attachmentUploadGateway\.ts$/,
            /\/maieutics-vscode\/webviewActorServer\.ts$/,
          ]
        ) {
          assertEquals(
            sources.filter((source) => retired.test(source)),
            [],
            `Conversation webview must not bundle ${retired}`,
          );
        }
      }
      assertEquals(
        sources.filter((source) => source.endsWith("/media/outputClient.js")),
        [],
        "A prepackaged output client would hide an extra Vue runtime in this bundle",
      );
      for (const name of ["runtime-dom", "runtime-core", "reactivity", "shared"]) {
        const modules = sources.filter((source) => source.includes(`/@vue/${name}/`));
        assertEquals(modules.length, 1, `Expected one Vue ${name} module: ${modules.join(", ")}`);
      }
      assertEquals(
        sources.filter((source) => retiredPackage.test(source) || retiredSource.test(source)),
        [],
        "Retired renderer dependencies are present in the bundle",
      );
    } finally {
      await Deno.remove(directory, { recursive: true });
    }
  });
}

Deno.test("public UI entry points exclude the retired rendering engine", async () => {
  const json = async <T>(path: string): Promise<T> =>
    JSON.parse(await Deno.readTextFile(new URL(path, deno))) as T;
  const [workspace, sdk, extension, lock] = await Promise.all([
    json<{ imports: Record<string, string> }>("deno.json"),
    json<{ exports: Record<string, string> }>("maieutics-plugin-sdk/deno.json"),
    json<{
      activationEvents: string[];
      contributes: Record<string, unknown>;
    }>("maieutics-vscode/package.json"),
    json<{ specifiers: Record<string, string>; npm: Record<string, unknown> }>("deno.lock"),
  ]);
  assertEquals(Object.keys(workspace.imports).filter((key) => retiredPackage.test(key)), []);
  assertEquals(Object.keys(sdk.exports).filter((key) => /^\.\/widgets(?:\/|$)/.test(key)), []);
  assertEquals(extension.contributes.notebooks, undefined);
  assertEquals(extension.contributes.notebookRenderer, undefined);
  assertEquals(
    extension.activationEvents.filter((event) => /^on(?:Notebook|Renderer):/.test(event)),
    [],
  );
  assertEquals(extension.contributes.customEditors, [{
    viewType: "maieutics.snapshot",
    displayName: "Maieutics Conversation",
    selector: [{ filenamePattern: "*.maieuticsnb" }],
    priority: "default",
  }]);
  assertEquals(
    [...Object.keys(lock.specifiers), ...Object.keys(lock.npm)].filter((entry) =>
      retiredPackage.test(entry)
    ),
    [],
    "Workspace lockfile contains a retired UI dependency",
  );
  for (
    const path of [
      "maieutics-vscode/renderer",
      "maieutics-vscode/media/turnRenderer.js",
      "maieutics-vscode/media/formRenderer.js",
      "maieutics-vscode/media/markdownSafety.js",
      "maieutics-vscode/media/outputClient.js",
      "maieutics-vscode/media/viewRenderer.js",
      "maieutics-vscode/media/widgetRenderer.js",
      "maieutics-plugin-sdk/widgets",
      "maieutics-plugin-sdk/ui/family.ts",
      "maieutics-plugin-sdk/ui/runtime.ts",
    ]
  ) {
    await assertRejects(
      () => Deno.lstat(new URL(path, deno)),
      Deno.errors.NotFound,
      undefined,
      `Retired UI path exists: ${path}`,
    );
  }
});

Deno.test("conversation find commands have scoped, rebindable shortcuts", async () => {
  const manifest = JSON.parse(
    await Deno.readTextFile(new URL("maieutics-vscode/package.json", deno)),
  ) as {
    contributes: {
      commands: { command: string }[];
      keybindings: { command: string; key: string; mac?: string; when: string }[];
    };
  };
  const commands = new Set(manifest.contributes.commands.map((item) => item.command));
  for (
    const id of [
      "maieutics.findConversation",
      "maieutics.findNextMatch",
      "maieutics.findPreviousMatch",
      "maieutics.closeConversationFind",
    ]
  ) {
    assert(commands.has(id), `missing conversation find command ${id}`);
  }
  const binding = (command: string) => {
    const item = manifest.contributes.keybindings.find((candidate) =>
      candidate.command === command
    );
    assert(item, `missing conversation find shortcut ${command}`);
    return item;
  };
  const open = binding("maieutics.findConversation");
  assertEquals(open.key, "ctrl+f");
  assertEquals(open.mac, "cmd+f");
  assert(open.when.includes("maieutics.conversationFindAvailable"));
  assert(open.when.includes("maieutics.conversationLive"));
  const next = binding("maieutics.findNextMatch");
  assertEquals(next.key, "f3");
  assert(next.when.includes("maieutics.conversationFindOpen"));
  assert(next.when.includes("!maieutics.composerFocus"));
  const previous = binding("maieutics.findPreviousMatch");
  assertEquals(previous.key, "shift+f3");
  const close = binding("maieutics.closeConversationFind");
  assertEquals(close.key, "escape");
  assert(close.when.includes("maieutics.conversationFindOpen"));
  assert(close.when.includes("!maieutics.quickInputActive"));
});
