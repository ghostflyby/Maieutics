declare module "*.vue" {
  import type { DefineComponent } from "vue";
  // deno-lint-ignore no-explicit-any
  const component: DefineComponent<any, any, any>;
  export default component;
}
