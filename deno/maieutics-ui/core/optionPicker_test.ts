import { assertEquals } from "@std/assert";
import { placeAnchoredPicker } from "./optionPicker.ts";

function anchor(left: number, top: number, width = 120, height = 32) {
  return { left, top, right: left + width, bottom: top + height, width, height };
}

Deno.test("anchored picker opens below a trigger with room", () => {
  const placement = placeAnchoredPicker(
    anchor(40, 40),
    { width: 800, height: 600 },
    180,
  );
  assertEquals(placement.above, false);
  assertEquals(placement.left, 40);
  assertEquals(placement.top, 78);
  assertEquals(placement.width, 360);
  assertEquals(placement.maxHeight, 330);
});

Deno.test("anchored picker flips above a trigger near the lower edge", () => {
  const placement = placeAnchoredPicker(
    anchor(200, 520),
    { width: 800, height: 600 },
    220,
  );
  assertEquals(placement.above, true);
  assertEquals(placement.left, 200);
  assertEquals(placement.top, 294);
  assertEquals(placement.maxHeight, 330);
  assertEquals(placement.top + 220 <= 520 - 6, true);
});

Deno.test("anchored picker stays inside narrow split editors", () => {
  const placement = placeAnchoredPicker(
    anchor(250, 500, 80),
    { width: 320, height: 520 },
    260,
  );
  assertEquals(placement.width, 304);
  assertEquals(placement.left, 8);
  assertEquals(placement.maxHeight <= 520 - 16, true);
  assertEquals(placement.top >= 8, true);
  assertEquals(placement.top + Math.min(260, placement.maxHeight) <= 512, true);
});

Deno.test("anchored picker caps height when both sides are short", () => {
  const placement = placeAnchoredPicker(
    anchor(40, 260),
    { width: 640, height: 520 },
    500,
  );
  assertEquals(placement.maxHeight <= 260 - 6 - 8, true);
  assertEquals(placement.top >= 8, true);
});
