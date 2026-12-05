import { type Node, parse } from "acorn";
import { transform } from "sucrase";

const upstream = new URL("./upstream/vitepress/src/", import.meta.url);

async function readModule(path: string): Promise<string> {
  try {
    return transform(await Deno.readTextFile(new URL(path, upstream)), {
      transforms: ["typescript"],
      disableESTransforms: true,
    }).code;
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) {
      throw new Error("Initialize VitePress with git submodule update --init before building.");
    }
    throw error;
  }
}

function declarations(source: string) {
  return parse(source, { ecmaVersion: "latest", sourceType: "module" }).body.map((node) =>
    node.type === "ExportNamedDeclaration" ? node.declaration : node
  );
}

function namedDeclaration(source: string, name: string): Node {
  for (const node of declarations(source)) {
    if (node?.type === "FunctionDeclaration" && node.id?.name === name) return node;
    if (node?.type === "VariableDeclaration") {
      const declaration = node.declarations.find((item) =>
        item.id.type === "Identifier" && item.id.name === name
      );
      if (declaration) return node;
    }
  }
  throw new Error(`VitePress adapter needs updating: missing ${name}.`);
}

function slice(source: string, node: Node): string {
  return source.slice(node.start, node.end);
}

function containerCalls(value: unknown, source: string): string[] {
  if (Array.isArray(value)) return value.flatMap((item) => containerCalls(item, source));
  if (typeof value !== "object" || value === null) return [];
  const node = value as Node & { callee?: { name?: string } };
  if (node.type === "CallExpression" && node.callee?.name === "createContainer") {
    return [slice(source, node)];
  }
  return Object.values(value).flatMap((item) => containerCalls(item, source));
}

function replaceOnce(source: string, from: string, to: string): string {
  if (source.split(from).length !== 2) {
    throw new Error(`VitePress adapter needs updating: expected one ${from}.`);
  }
  return source.replace(from, to);
}

/** Build the product subset from the checked-out submodule, never from a copied source snapshot. */
export async function buildVitePress(): Promise<string> {
  const containers = await readModule("node/markdown/plugins/containers.ts");
  let helper = slice(containers, namedDeclaration(containers, "createContainer"));
  helper = replaceOnce(
    helper,
    "references: env.references",
    "references: env.references, documentId: env.documentId, template: env.template",
  );
  // Keep the existing class order in the product's rendering snapshots.
  helper = helper.replaceAll("${klass} custom-block", "custom-block ${klass}");
  const calls = containerCalls(namedDeclaration(containers, "containerPlugin"), containers);
  if (calls.length === 0) {
    throw new Error("VitePress adapter needs updating: no ordinary containers.");
  }

  const alerts = await readModule("node/markdown/plugins/githubAlerts.ts");
  const client = await readModule("client/app/components/ClientOnly.ts");
  const clientBody: string[] = [];
  for (const node of declarations(client)) {
    if (!node) continue;
    if (node.type === "ImportDeclaration") {
      if (node.source.value !== "vue") {
        throw new Error("Unexpected VitePress ClientOnly dependency.");
      }
      const bindings = node.specifiers.map((specifier) => {
        if (specifier.type !== "ImportSpecifier" || specifier.imported.type !== "Identifier") {
          throw new Error("Unsupported VitePress ClientOnly import.");
        }
        return `${specifier.imported.name}: ${specifier.local.name}`;
      });
      clientBody.push(`const {${bindings.join(",")}} = Vue;`);
    } else clientBody.push(slice(client, node));
  }
  namedDeclaration(client, "ClientOnly");
  const factory = `(() => {${clientBody.join("\n")}\nreturn ClientOnly;})()`;
  return `// Generated from the VitePress submodule by build_vitepress.ts (MIT).
import container from "markdown-it-container";
${helper}
export function containerPlugin(md, containerOptions = {}) {
  for (const [plugin, name, options] of [${calls.join(",\n")}]) plugin(md, name, options);
}
${alerts}
export const clientOnlyFactory = ${JSON.stringify(factory)};
`;
}

if (import.meta.main) {
  const output = new URL("./dist/build/", import.meta.url);
  await Deno.mkdir(output, { recursive: true });
  await Deno.writeTextFile(new URL("vitepress.js", output), await buildVitePress());
}
