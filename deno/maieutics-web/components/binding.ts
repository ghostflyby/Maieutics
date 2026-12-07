import { type Component, createApp, h, shallowRef } from "vue";

/** Caller owns the binding and business state; the handle owns only its Vue attachment. */
export function mountComponent<T extends object>(
  element: HTMLElement,
  component: Component,
  initial: T,
  options: { props?: boolean } = {},
) {
  const binding = shallowRef(initial);
  let closed = false;
  const app = createApp({
    render: () => h(component, options.props ? binding.value : { model: binding.value }),
  });
  app.mount(element);
  return {
    update(next: T) {
      if (closed) throw new Error("component_closed");
      binding.value = next;
    },
    unmount() {
      if (!closed) {
        closed = true;
        app.unmount();
      }
    },
  };
}
