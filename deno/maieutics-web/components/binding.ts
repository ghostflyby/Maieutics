import { defaultLocalizer, type Localizer } from "../localize.ts";
import {
  type Component,
  createApp,
  defineComponent,
  h,
  type PropType,
  shallowRef,
  type VNodeChild,
} from "vue";

/** A view has one explicit binding and returns its own semantic root, not a binding wrapper. */
export function boundComponent<T extends object>(
  name: string,
  render: (model: T, localize: Localizer) => VNodeChild,
) {
  return defineComponent({
    name,
    props: {
      localize: { type: Function as PropType<Localizer>, default: defaultLocalizer },
      model: { type: Object as PropType<T>, required: true },
    },
    setup: (props) => () => render(props.model as T, props.localize),
  });
}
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
export const action = (label: string, onClick: () => void, disabled = false, kind = "") =>
  h("button", { type: "button", onClick, disabled, class: kind }, label);
