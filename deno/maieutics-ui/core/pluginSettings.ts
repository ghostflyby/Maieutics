/** Bounded helpers for the declarative plugin settingsSchema subset. */
export type PluginSettingsSchema = Record<string, unknown>;
export type PluginSettingsValues = Record<string, unknown>;
export type PluginSettingsDraft = Record<string, unknown>;

export interface PluginSettingsValidationError {
  readonly path: string;
  readonly key: string;
  readonly args?: readonly (string | number)[];
  readonly raw?: string;
}

const maximumJsonCharacters = 64_000;

function record(value: unknown): Record<string, unknown> | undefined {
  return value && typeof value === "object" && !Array.isArray(value)
    ? value as Record<string, unknown>
    : undefined;
}

export function schemaType(node: Record<string, unknown>): string {
  return typeof node.type === "string" ? node.type : "";
}

export function schemaProperties(
  node: Record<string, unknown>,
): readonly [string, Record<string, unknown>][] {
  const properties = record(node.properties);
  if (!properties) return [];
  return Object.entries(properties).flatMap(([name, value]) => {
    const child = record(value);
    return child ? [[name, child] as const] : [];
  });
}

export function schemaRequired(node: Record<string, unknown>, name: string): boolean {
  return Array.isArray(node.required) && node.required.includes(name);
}

export function schemaEnum(node: Record<string, unknown>): readonly unknown[] {
  return Array.isArray(node.enum) ? node.enum : [];
}

export function schemaWriteOnly(node: Record<string, unknown>): boolean {
  if (node.writeOnly === true) return true;
  const items = record(node.items);
  return node.type === "array" && items !== undefined && schemaWriteOnly(items);
}

export function schemaDefault(node: Record<string, unknown>): unknown {
  return Object.hasOwn(node, "default") ? structuredClone(node.default) : undefined;
}

export function schemaTitle(node: Record<string, unknown>, name: string): string {
  return typeof node.title === "string" && node.title.trim() ? node.title : name;
}

export function schemaDescription(node: Record<string, unknown>): string {
  return typeof node.description === "string" ? node.description : "";
}

function cloneValue(value: unknown): unknown {
  if (value === undefined) return undefined;
  try {
    return structuredClone(value);
  } catch {
    return value;
  }
}

function initialDraft(node: Record<string, unknown>, value: unknown, top: boolean): unknown {
  const type = schemaType(node);
  if (!top && schemaWriteOnly(node)) return undefined;
  const enumValues = schemaEnum(node);
  if (type !== "object" && type !== "array" && enumValues.length > 0) {
    const initial = value === undefined ? schemaDefault(node) : value;
    return initial === undefined ? encodeEnumValue(enumValues[0]) : encodeEnumValue(initial);
  }
  if (type === "object") {
    const object = record(value) ?? {};
    const output: Record<string, unknown> = {};
    const properties = schemaProperties(node);
    if (properties.length > 0) {
      for (const [name, child] of properties) {
        const childValue = Object.hasOwn(object, name) ? object[name] : schemaDefault(child);
        output[name] = initialDraft(child, childValue, false);
      }
      if (node.additionalProperties !== false) {
        for (const [name, childValue] of Object.entries(object)) {
          if (!properties.some(([declared]) => declared === name)) {
            output[name] = cloneValue(childValue);
          }
        }
      }
      return output;
    }
    return JSON.stringify(object, null, 2);
  }
  if (type === "array") {
    const items = record(node.items);
    const array = Array.isArray(value) ? value : [];
    if (node.additionalProperties === false && !items) return [];
    return array.map((item) => items ? initialDraft(items, item, false) : cloneValue(item));
  }
  if (type === "boolean") return value === true;
  if (type === "null") return value === null ? "null" : value === undefined ? "" : String(value);
  if (value === null || value === undefined) return "";
  return String(value);
}

export function pluginSettingsDraft(
  schema: PluginSettingsSchema,
  settings: PluginSettingsValues | undefined,
): PluginSettingsDraft {
  const value = initialDraft(schema, settings ?? {}, true);
  return record(value) ?? {};
}

export function encodeEnumValue(value: unknown): string {
  try {
    return JSON.stringify(value);
  } catch {
    return String(value);
  }
}

export function decodeEnumValue(raw: string): unknown {
  try {
    return JSON.parse(raw);
  } catch {
    return raw;
  }
}

export function newPluginSettingItem(node: Record<string, unknown>): unknown {
  const draft = initialDraft(node, schemaDefault(node), false);
  return draft === undefined ? "" : draft;
}

export function formatSchemaValue(node: Record<string, unknown>, value: unknown): string {
  if (value === undefined || value === null) return "";
  if (Array.isArray(schemaEnum(node)) && schemaEnum(node).length > 0) {
    return encodeEnumValue(value);
  }
  if (typeof value === "string") return value;
  if (typeof value === "boolean" || typeof value === "number") return String(value);
  return JSON.stringify(value, null, 2) ?? "";
}

function validateScalar(node: Record<string, unknown>, value: unknown, path: string): {
  value?: unknown;
  errors: PluginSettingsValidationError[];
} {
  const errors: PluginSettingsValidationError[] = [];
  const type = schemaType(node);
  const enumValues = schemaEnum(node);
  if (enumValues.length > 0) {
    const text = String(value ?? "");
    const decoded = decodeEnumValue(text);
    if (enumValues.some((candidate) => JSON.stringify(candidate) === JSON.stringify(decoded))) {
      return { value: decoded, errors };
    }
    if (enumValues.some((candidate) => typeof candidate === "string" && candidate === text)) {
      return { value: text, errors };
    }
    errors.push({ path, key: "pluginSettingInvalidOption" });
    return { errors };
  }
  if (type === "boolean") {
    if (typeof value === "string") {
      if (value === "true") return { value: true, errors };
      if (value === "false") return { value: false, errors };
      errors.push({ path, key: "pluginSettingInvalid" });
      return { errors };
    }
    return { value: value === true, errors };
  }
  if (type === "null") return { value: null, errors };
  if (type === "string") {
    if (typeof value !== "string") return { value: undefined, errors };
    const maxLength = typeof node.maxLength === "number" ? node.maxLength : undefined;
    if (maxLength !== undefined && value.length > maxLength) {
      errors.push({
        path,
        key: "pluginSettingMaxLength",
        args: [maxLength],
      });
      return { errors };
    }
    return { value, errors };
  }
  if (type === "integer" || type === "number") {
    const text = typeof value === "string" ? value.trim() : String(value ?? "");
    if (text.length === 0) return { errors };
    const number = Number(text);
    if (!Number.isFinite(number) || (type === "integer" && !Number.isInteger(number))) {
      errors.push({
        path,
        key: type === "integer" ? "pluginSettingInteger" : "pluginSettingNumber",
      });
      return { errors };
    }
    if (typeof node.minimum === "number" && number < node.minimum) {
      errors.push({ path, key: "pluginSettingMinimum", args: [node.minimum] });
      return { errors };
    }
    if (typeof node.maximum === "number" && number > node.maximum) {
      errors.push({ path, key: "pluginSettingMaximum", args: [node.maximum] });
      return { errors };
    }
    return { value: number, errors };
  }
  return { value, errors };
}

function convertNode(
  node: Record<string, unknown>,
  draft: unknown,
  path: string,
  required: boolean,
  errors: PluginSettingsValidationError[],
): { present: boolean; value?: unknown } {
  if (schemaWriteOnly(node)) {
    if (schemaType(node) === "array") {
      if (!Array.isArray(draft)) return { present: false };
    } else if (draft === undefined || draft === "" || draft === null) {
      return { present: false };
    }
  }
  const type = schemaType(node);
  if (type === "object") {
    const properties = schemaProperties(node);
    if (properties.length === 0) {
      if (draft === undefined || draft === "") {
        if (required) {
          errors.push({ path, key: "pluginSettingRequired" });
          return { present: false };
        }
        return { present: false };
      }
      try {
        const parsed = JSON.parse(String(draft));
        if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
          errors.push({ path, key: "pluginSettingJson" });
          return { present: false };
        }
        return { present: true, value: parsed };
      } catch {
        errors.push({ path, key: "pluginSettingJson" });
        return { present: false };
      }
    }
    const source = record(draft) ?? {};
    const output: Record<string, unknown> = {};
    for (const [name, child] of properties) {
      const childPath = path ? `${path}.${name}` : name;
      const converted = convertNode(
        child,
        source[name],
        childPath,
        schemaRequired(node, name),
        errors,
      );
      if (converted.present) output[name] = converted.value;
    }
    if (node.additionalProperties !== false) {
      for (const [name, value] of Object.entries(source)) {
        if (!properties.some(([declared]) => declared === name)) output[name] = cloneValue(value);
      }
    }
    return { present: true, value: output };
  }
  if (type === "array") {
    const items = record(node.items);
    const values = Array.isArray(draft) ? draft : [];
    if (values.length === 0) {
      if (required && !schemaWriteOnly(node)) {
        errors.push({ path, key: "pluginSettingRequired" });
        return { present: false };
      }
      return { present: true, value: [] };
    }
    const output: unknown[] = [];
    for (let index = 0; index < values.length; index++) {
      const item = values[index];
      if (!items) {
        output.push(cloneValue(item));
        continue;
      }
      const childPath = `${path}[${index}]`;
      if (schemaWriteOnly(items) && (item === undefined || item === "" || item === null)) continue;
      const converted = convertNode(items, item, childPath, false, errors);
      if (converted.present) output.push(converted.value);
    }
    if (output.length === 0 && schemaWriteOnly(node)) return { present: false };
    return { present: true, value: output };
  }
  if (draft === undefined || draft === "" || draft === null) {
    if (required) {
      errors.push({ path, key: "pluginSettingRequired" });
      return { present: false };
    }
    return { present: false };
  }
  const result = validateScalar(node, draft, path);
  errors.push(...result.errors);
  return result.errors.length > 0 ? { present: false } : { present: true, value: result.value };
}

export function preparePluginSettingsPayload(
  schema: PluginSettingsSchema,
  draft: PluginSettingsDraft,
): { payload: PluginSettingsValues; errors: PluginSettingsValidationError[] } {
  const errors: PluginSettingsValidationError[] = [];
  const converted = convertNode(schema, draft, "", true, errors);
  return {
    payload: record(converted.value) ?? {},
    errors,
  };
}

export function parsePluginSettingsJson(text: string): { value?: unknown; ok: boolean } {
  if (text.length > maximumJsonCharacters) return { ok: false };
  try {
    return { ok: true, value: JSON.parse(text) };
  } catch {
    return { ok: false };
  }
}
