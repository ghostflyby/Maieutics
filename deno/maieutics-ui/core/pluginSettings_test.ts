import { assertEquals } from "@std/assert";
import { pluginSettingsDraft, preparePluginSettingsPayload } from "./pluginSettings.ts";

const schema = {
  type: "object",
  required: ["mode", "count"],
  additionalProperties: false,
  properties: {
    mode: { type: "string", enum: ["fast", "full"], default: "full" },
    count: { type: "integer", minimum: 0, maximum: 5, default: 1 },
    nested: {
      type: "object",
      properties: {
        label: { type: "string", default: "base" },
        enabled: { type: "boolean", default: false },
      },
    },
    tags: { type: "array", items: { type: "string" }, default: [] },
    secret: { type: "string", writeOnly: true, default: "should-not-leak" },
    secrets: {
      type: "array",
      items: { type: "string", writeOnly: true },
    },
  },
};

Deno.test("plugin settings drafts omit write-only values while applying defaults", () => {
  const draft = pluginSettingsDraft(schema, {
    mode: "fast",
    count: 3,
    nested: { label: "value", enabled: true },
    tags: ["a"],
    secret: "stored-secret",
  });
  assertEquals(draft.mode, '"fast"');
  assertEquals(draft.count, "3");
  assertEquals(draft.nested, { label: "value", enabled: true });
  assertEquals(draft.tags, ["a"]);
  assertEquals(draft.secret, undefined);
  assertEquals(draft.secrets, undefined);
});

Deno.test("plugin settings payload coerces typed values and preserves or omits secrets", () => {
  const draft = pluginSettingsDraft(schema, {
    mode: "full",
    count: 1,
    nested: { label: "base", enabled: false },
    tags: ["one"],
    secret: "stored-secret",
  });
  draft.count = "4";
  draft.nested = { label: "changed", enabled: true };
  draft.secrets = ["new-secret", ""];
  const { payload, errors } = preparePluginSettingsPayload(
    schema as Record<string, unknown>,
    draft as Record<string, unknown>,
  );
  assertEquals(errors, []);
  assertEquals(payload.count, 4);
  assertEquals(payload.mode, "full");
  assertEquals(payload.nested, { label: "changed", enabled: true });
  assertEquals(payload.tags, ["one"]);
  assertEquals(Object.hasOwn(payload, "secret"), false);
  assertEquals(payload.secrets, ["new-secret"]);
});

Deno.test("plugin settings validation reports required, numeric, and enum errors", () => {
  const draft = pluginSettingsDraft(schema as Record<string, unknown>, {});
  draft.mode = "";
  draft.count = "9";
  const invalid = preparePluginSettingsPayload(
    schema as Record<string, unknown>,
    draft as Record<string, unknown>,
  );
  assertEquals(invalid.errors.length > 0, true);
  assertEquals(invalid.errors.some((error) => error.key === "pluginSettingMaximum"), true);

  draft.count = "2.5";
  const nonInteger = preparePluginSettingsPayload(
    schema as Record<string, unknown>,
    draft as Record<string, unknown>,
  );
  assertEquals(nonInteger.errors.some((error) => error.key === "pluginSettingInteger"), true);

  const empty = pluginSettingsDraft({
    type: "object",
    required: ["value"],
    properties: {
      value: { type: "string" },
    },
  }, {});
  const missing = preparePluginSettingsPayload(
    { type: "object", required: ["value"], properties: { value: { type: "string" } } },
    empty,
  );
  assertEquals(missing.errors[0].key, "pluginSettingRequired");
});

Deno.test("clearing a write-only array explicitly sends an empty array", () => {
  const draft = pluginSettingsDraft(schema, { secrets: ["stored"] });
  assertEquals(draft.secrets, undefined);
  draft.secrets = [];
  const { payload, errors } = preparePluginSettingsPayload(
    schema as Record<string, unknown>,
    draft as Record<string, unknown>,
  );
  assertEquals(errors, []);
  assertEquals(payload.secrets, []);
});

Deno.test("plugin settings write-only secrets stay optional until entered", () => {
  const schemaWithSecret = {
    type: "object",
    required: ["secret"],
    properties: { secret: { type: "string", writeOnly: true } },
  };
  const draft = pluginSettingsDraft(schemaWithSecret, {});
  const omitted = preparePluginSettingsPayload(schemaWithSecret, draft);
  assertEquals(omitted.errors, []);
  assertEquals(omitted.payload, {});

  draft.secret = "new-secret";
  const entered = preparePluginSettingsPayload(schemaWithSecret, draft);
  assertEquals(entered.errors, []);
  assertEquals(entered.payload, { secret: "new-secret" });
});

Deno.test("write-only primitive enum and boolean inputs accept masked text values", () => {
  const schema = {
    type: "object",
    properties: {
      secretMode: { type: "string", enum: ["true", "false"], writeOnly: true },
      secretBool: { type: "boolean", writeOnly: true },
    },
  };
  const draft = pluginSettingsDraft(schema, {});
  draft.secretMode = "true";
  draft.secretBool = "true";
  const { payload, errors } = preparePluginSettingsPayload(schema, draft);
  assertEquals(errors, []);
  assertEquals(payload, { secretMode: "true", secretBool: true });
});
