import { browserConfig } from "../vite.ts";

export default browserConfig(new URL("./", import.meta.url));
