/** Process ownership adapter used after the host has launched the child. */
import type { Codec } from "./codec.ts";
import type { CodecValueTypes } from "./type-utils.ts";
import type { Transport } from "./transport.ts";
import { aggregateFailures } from "./failures.ts";
import { type ActorHandle, type Remote, spawn, type SpawnOptions } from "../spawn_worker.ts";

export interface ProcessActorOwner {
  readonly transport: Transport;
  readonly completion: Promise<void>;
  /** OS process id assigned to the launched child. */
  readonly pid: number;
  stop(): Promise<void>;
}

/**
 * A process actor: the remote RPC surface, the actor lifecycle handle, and the
 * pid of the spawned child. `pid` is reserved by the handle, so a remote
 * member with the same name is not exposed.
 */
export type SpawnedProcess<T, Pass = never> =
  & Omit<Remote<T, Pass>, "pid">
  & ActorHandle
  & {
    /** OS process id assigned to the launched child. */
    readonly pid: number;
  };

/** Establish the Actor while retaining both startup and child-shutdown failures. */
export async function connectProcessActor<
  T,
  const C extends readonly Codec<unknown>[] = readonly Codec<unknown>[],
>(
  owner: ProcessActorOwner,
  options: SpawnOptions<C> = {},
): Promise<SpawnedProcess<T, CodecValueTypes<C>>> {
  void owner.completion.catch(() => {});
  let actor: Remote<T, CodecValueTypes<C>> & ActorHandle;
  try {
    actor = await spawn<T, C>(owner.transport, options);
  } catch (error) {
    try {
      await owner.stop();
    } catch (cleanup) {
      throw aggregateFailures([error, cleanup], "Actor process startup and cleanup failed", {
        cause: error,
      });
    }
    throw error;
  }
  const completion = Promise.allSettled([actor.completion, owner.completion]).then((results) => {
    const errors = results.flatMap((result) => result.status === "rejected" ? [result.reason] : []);
    if (errors.length) throw aggregateFailures(errors, "Actor process cleanup failed");
  });
  void completion.catch(() => {});
  return new Proxy(actor, {
    get(target, property) {
      if (property === "pid") return owner.pid;
      if (property === "completion") return completion;
      if (property === "dispose") {
        return () => {
          void target.dispose();
          return completion;
        };
      }
      return Reflect.get(target, property);
    },
  }) as SpawnedProcess<T, CodecValueTypes<C>>;
}
