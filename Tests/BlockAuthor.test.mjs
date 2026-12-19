// Run with node --test Tests/BlockAuthor.test.mjs. No browser or live account.
import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import { test } from "node:test";
import assert from "node:assert/strict";

const script = readFileSync(new URL("../App/BlockAuthor.js", import.meta.url), "utf8");
const page = "https://example.invalid/user/test";

function fixture() {
  const element = {
    getClientRects: () => [{}], getBoundingClientRect: () => ({left: 50, right: 86, top: 30, bottom: 56}),
    contains: () => false, closest: () => null, querySelectorAll: () => [], getAttribute: () => null
  };
  const events = [];
  const dotButton = {
    ...element,
    querySelectorAll: selector => selector==="svg[viewBox]" ? [{getAttribute: () => "0, 0, 12, 4"}] : [],
    dispatchEvent: () => events.push("hover")
  };
  const detail = {...element, querySelectorAll: selector => selector.includes('[aria-haspopup="true"] button') ? [dotButton] : []};
  const header = {...element, closest: selector => selector==='[data-e2e="user-detail"]' ? detail : null};
  const item = {...element, innerText: "拉黑", click: () => events.push("action")};
  const menu = {...element, querySelectorAll: () => [item]};
  const confirm = {...element, innerText: "确定", click: () => events.push("confirm")};
  const dialog = {...element, innerText: "确定拉黑该作者？", querySelectorAll: () => [confirm]};
  const document = {querySelectorAll(selector) {
    if (selector.includes('[data-e2e="user-info"]')) return [header];
    if (selector.includes('[data-e2e="user-detail"]')) return [detail];
    if (selector.includes('[role="menu"]') && events.includes("hover")) return [menu];
    if (selector.includes('[role="dialog"]') && events.at(-1)==="action") return [dialog];
    if (selector.includes('[role="alert"]') && events.includes("confirm")) return [{...element, innerText:"拉黑成功"}];
    return [];
  }};
  const run = runInNewContext(script, {document, location: new URL(page), MouseEvent: class {},
    getComputedStyle: () => ({visibility: "visible"})});
  return {run, events, item, dialog};
}

test("the profile actions are siblings of user-info, with an unlabelled ellipsis", () => {
  const {run,events} = fixture();
  let state = "find";
  for (const expected of ["hover","confirm","result","blocked"]) {
    state = run(page,state,700);
    assert.equal(state,expected);
  }
  assert.deepEqual(events,["hover","action","confirm"]);
});

test("stop on redirection, already blocked, or unrelated confirmation", () => {
  const {run,events,item,dialog} = fixture();
  assert.equal(run(page+"2","find",700),"moved");
  assert.equal(run(page,"find",700),"hover");
  item.innerText="解除拉黑";
  assert.equal(run(page,"hover",700),"already");
  assert.deepEqual(events,["hover"]);
  item.innerText="拉黑";
  assert.equal(run(page,"hover",700),"confirm");
  dialog.innerText="确认取消拉黑？";
  assert.equal(run(page,"confirm",700),"manual");
  dialog.innerText="安全验证";
  assert.equal(run(page,"confirm",700),"verify");
  assert.deepEqual(events,["hover","action"]);
});
