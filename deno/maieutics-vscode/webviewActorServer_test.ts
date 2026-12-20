/// <reference lib="deno.ns" />
import { observeState, viewStateCodec } from "./liveState.ts";
import { assert, assertEquals, assertRejects } from "@std/assert";
import {
  type ActorConnection,
  createActorConnection,
  type MessageTransport,
  messageTransport,
} from "@maieutics/plugin-sdk/actor/browser";
import {
  ACTOR_ENVELOPE,
  actorEnvelope,
  type ConversationActors,
  type FormSurfaceActions,
  type ManagementSurface,
  readActorEnvelope,
  type SessionSurface,
  type ViewSurface,
} from "./actorProtocol.ts";
import { createFormSurface } from "./conversationFormsSurface.ts";
import { WebviewActorServer } from "./webviewActorServer.ts";

async function budget<T>(task: Promise<T>): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      task,
      new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new Error("Webview Actor event did not arrive")), 5000);
      }),
    ]);
  } finally {
    clearTimeout(timer);
  }
}

function inbox<T>() {
  const values: T[] = [], waiters: Array<(value: T) => void> = [];
  return {
    push(value: T) {
      const waiter = waiters.shift();
      if (waiter) waiter(value);
      else values.push(value);
    },
    next(): Promise<T> {
      return values.length
        ? Promise.resolve(values.shift() as T)
        : new Promise((resolve) => waiters.push(resolve));
    },
  };
}

function viewSurface(onForm: (message: unknown) => Promise<void>): ViewSurface {
  const noop = () => Promise.resolve();
  return {
    frame: noop,
    failure: noop,
    plugin: noop,
    presentation: noop,
    form: onForm,
    active: noop,
    dimInactive: noop,
    command: noop,
  };
}

function fixture(
  options: {
    generation?: string;
    handshakeTimeoutMs?: number;
    deferClient?: boolean;
  } = {},
) {
  const generation = options.generation ?? "generation-1";
  const lifetime = new AbortController();
  const forms = inbox<Record<string, unknown>>();
  const views = inbox<unknown>();
  const logs: string[] = [];
  const posted: unknown[] = [];
  const clientTransport: MessageTransport = messageTransport({
    send: (frame) => server.receive(actorEnvelope(frame, generation)),
  });
  const server = new WebviewActorServer({
    generation,
    handshakeTimeoutMs: options.handshakeTimeoutMs,
    actors: {
      session: {} as SessionSurface,
      management: {} as ManagementSurface,
      forms: createFormSurface((message) => {
        forms.push(message as Record<string, unknown>);
        return Promise.resolve();
      }) as FormSurfaceActions,
      rendering: { deliver: () => Promise.resolve() },
    },
    post: (envelope) => {
      const frame = readActorEnvelope(envelope);
      assert(frame !== undefined);
      assertEquals(frame.generation, generation);
      posted.push(frame[ACTOR_ENVELOPE]);
      clientTransport.deliver(frame[ACTOR_ENVELOPE]);
      return Promise.resolve(true);
    },
    signal: lifetime.signal,
    log: (message) => logs.push(message),
  });
  let client: ActorConnection<ConversationActors> | undefined;
  const connectClient = () =>
    client ??= createActorConnection<ConversationActors>(clientTransport, {
      codecs: [viewStateCodec],
      actors: {
        view: viewSurface((message) => {
          views.push(message);
          return Promise.resolve();
        }),
      },
      signal: lifetime.signal,
    });
  if (!options.deferClient) connectClient();
  return {
    generation,
    server,
    connectClient,
    get client() {
      if (!client) throw new Error("The fixture client has not connected");
      return client;
    },
    forms,
    views,
    logs,
    posted,
    lifetime,
    async dispose() {
      const results = await Promise.allSettled([
        server.dispose(),
        Promise.resolve(client?.close()),
      ]);
      assertEquals(
        results.filter((result) => result.status === "rejected"),
        [],
        "Both connection owners must finish cleanup",
      );
    },
  };
}

Deno.test("Webview Actor handshake starts only after the first loaded frame", async () => {
  const f = fixture({ deferClient: true });
  try {
    assertEquals(f.posted, [], "No frame may reach a Webview that has not loaded");
    f.connectClient();
    assert(f.posted.length > 0);
    await budget(f.client.ready);
    assertEquals(f.logs, []);
  } finally {
    await f.dispose();
  }
});

Deno.test("Webview form lifecycle calls reach the host form bridge", async () => {
  const f = fixture();
  try {
    await budget(f.client.ready);
    const forms = f.client.actor("forms");
    await budget(forms.mount("model-1", "view-1"));
    assertEquals(await budget(f.forms.next()), {
      source: "maieutics-form",
      type: "mount",
      modelId: "model-1",
      viewId: "view-1",
    });
    await budget(forms.event("model-1", "view-1", "submit", { values: { a: 1 } }));
    assertEquals((await budget(f.forms.next())).type, "event");
    await budget(forms.unmount("model-1", "view-1"));
    assertEquals((await budget(f.forms.next())).type, "unmount");
    await assertRejects(() => forms.mount("", "view-2"), Error, "Invalid form attachment identity");
  } finally {
    await f.dispose();
  }
});

Deno.test("Host form state travels through the Webview view actor", async () => {
  const f = fixture();
  try {
    await budget(f.client.ready);
    const state = { title: "form", fields: [] };
    await budget(f.server.postView("form", {
      source: "maieutics-form",
      type: "state",
      modelId: "model-1",
      state,
    }));
    assertEquals(await budget(f.views.next()), {
      source: "maieutics-form",
      type: "state",
      modelId: "model-1",
      state,
    });
  } finally {
    await f.dispose();
  }
});

Deno.test("Webview form calls enforce attachment identity and budget", async () => {
  const f = fixture();
  try {
    await budget(f.client.ready);
    const forms = f.client.actor("forms");
    await assertRejects(
      () => forms.event("model", "unmounted", "submit"),
      Error,
      "no mounted attachment",
    );
    for (let index = 0; index < 128; index++) {
      await budget(forms.mount(`model-${index}`, `view-${index}`));
    }
    await assertRejects(
      () => forms.mount("model-overflow", "view-overflow"),
      Error,
      "attachment budget",
    );
  } finally {
    await f.dispose();
  }
});

Deno.test("Disposing the host endpoint terminates the Webview connection", async () => {
  const f = fixture();
  await budget(f.client.ready);
  await f.server.dispose();
  const reason = await budget(f.client.closed);
  assert(reason instanceof Error || typeof reason === "string");
  f.lifetime.abort();
});

Deno.test("Actor frames from another panel generation are ignored", async () => {
  const f = fixture();
  try {
    assert(f.server.receive(actorEnvelope({ type: "actor:hello" }, "old-generation")));
    await budget(f.client.ready);
    assert(f.server.receive(actorEnvelope({ type: "dispose" }, "old-generation")));
    await budget(f.client.actor("forms").mount("model", "view"));
    assertEquals((await budget(f.forms.next())).type, "mount");
  } finally {
    await f.dispose();
  }
});

Deno.test("Actor handshake budget starts only when the Webview is ready", async () => {
  const f = fixture({ handshakeTimeoutMs: 20, deferClient: true });
  try {
    assertEquals(f.posted, []);
    await new Promise((resolve) => setTimeout(resolve, 80));
    f.connectClient();
    await budget(f.client.ready);
    await budget(f.client.actor("forms").mount("model", "view"));
    assertEquals((await budget(f.forms.next())).type, "mount");
    assertEquals(f.logs, []);
  } finally {
    await f.dispose();
  }
});

Deno.test("A same-generation document reload keeps the new connection alive", async () => {
  const generation = "reload-generation";
  const lifetime = new AbortController();
  const forms = inbox<Record<string, unknown>>();
  const active: { transport?: MessageTransport } = {};
  const server = new WebviewActorServer({
    generation,
    signal: lifetime.signal,
    actors: {
      session: {} as SessionSurface,
      management: {} as ManagementSurface,
      forms: createFormSurface((message) => {
        forms.push(message as Record<string, unknown>);
        return Promise.resolve();
      }),
      rendering: { deliver: () => Promise.resolve() },
    },
    post: (envelope) => {
      const frame = readActorEnvelope(envelope);
      assert(frame !== undefined);
      active.transport?.deliver(frame[ACTOR_ENVELOPE]);
      return Promise.resolve(true);
    },
    log: () => {},
  });
  const connect = () => {
    const transport = messageTransport({
      send: (frame) => server.receive(actorEnvelope(frame, generation)),
    });
    active.transport = transport;
    return createActorConnection<ConversationActors>(transport, {
      codecs: [viewStateCodec],
      actors: { view: viewSurface(() => Promise.resolve()) },
      signal: lifetime.signal,
    });
  };
  const first = connect();
  await budget(first.ready);
  const second = connect();
  try {
    await budget(second.ready);
    await budget(second.actor("forms").mount("model", "view"));
    assertEquals((await budget(forms.next())).type, "mount");
  } finally {
    await server.dispose();
    first.close();
    second.close();
    lifetime.abort();
  }
});

Deno.test("Live view refs deliver initial and updated state and release on abort", async () => {
  const f = fixture();
  try {
    await budget(f.client.ready);
    f.server.state.sources.draft.value = { text: "first", items: [] };
    const refs = await budget(f.client.actor("live").subscribe());
    assertEquals(refs.draft.value?.text, "first");
    const seen = Promise.withResolvers<void>();
    const controller = new AbortController();
    const noop = () => {};
    observeState(refs, controller.signal, {
      profile: noop,
      usage: noop,
      plan: noop,
      context: noop,
      draft(value) {
        if (value?.text === "second") seen.resolve();
      },
    });
    f.server.state.sources.draft.value = { text: "second", items: [] };
    await budget(seen.promise);
    controller.abort();
    for (const ref of Object.values(refs)) assertEquals(ref.status.value.kind, "closed");
  } finally {
    await f.dispose();
  }
});
