import { TeX } from "mathjax-full/js/input/tex.js";
import { STATE } from "mathjax-full/js/core/MathItem.js";
import { SerializedMmlVisitor } from "mathjax-full/js/core/MmlTree/SerializedMmlVisitor.js";
import { liteAdaptor } from "mathjax-full/js/adaptors/liteAdaptor.js";
import { HTMLDocument } from "mathjax-full/js/handlers/html/HTMLDocument.js";
import "mathjax-full/js/input/tex/base/BaseConfiguration.js";
import "mathjax-full/js/input/tex/ams/AmsConfiguration.js";
import "mathjax-full/js/input/tex/newcommand/NewcommandConfiguration.js";

const visitor = new SerializedMmlVisitor();
const adaptor = liteAdaptor();

/** Stop before typesetting. Each TeX input owns its macros and equation numbering. */
export function compileMath(source: string, display: boolean): string {
  const tex = new TeX({
    packages: ["base", "ams", "newcommand"],
    maxBuffer: 4096,
    maxMacros: 1000,
  });
  const document = new HTMLDocument(adaptor.parse("", "text/html"), adaptor, { InputJax: tex });
  const root = document.convert(source, { display, end: STATE.COMPILED });
  if (!("kind" in root) || tex.parseOptions.error) throw new Error("invalid_math");
  const html = visitor.visitTree(root);
  if (html.length > 200_000 || html.includes("data-mjx-error=") || html.includes("<merror")) {
    throw new Error("invalid_math");
  }
  return html;
}
