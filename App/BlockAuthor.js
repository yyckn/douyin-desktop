(url, state, elapsed) => {
  // Never continue on a redirected profile or press an unrelated confirmation.
  if (location.origin + location.pathname.replace(/\/$/, "") !== url) return "moved";
  const visible = e => e.getClientRects().length && getComputedStyle(e).visibility === "visible";
  const all = (root, selector) => [...root.querySelectorAll(selector)].filter(visible);
  const text = e => e.innerText?.trim() || "";
  const dialogs = all(document, '[role="dialog"],.semi-modal,.semi-modal-content,[aria-modal="true"]');
  const notices = all(document, '[role="alert"],[role="status"],.semi-toast-content,.semi-toast,.douyin-toast');
  const notice = notices.map(text).join("\n");
  if (all(document, '#captcha_container,iframe[src*="captcha"]').length ||
      dialogs.some(e => /安全验证|请完成验证|拖动滑块/.test(text(e)))) return "verify";
  if (dialogs.some(e => /扫码登录|登录后继续|登录后使用/.test(text(e)))) return "login";
  if (/拉黑失败|加入黑名单失败|操作过于频繁/.test(notice)) return "failed";
  if (/拉黑成功|已拉黑|已加入黑名单|加入黑名单成功/.test(notice)) return "blocked";

  const innermost = nodes => nodes.filter(e => !nodes.some(other => other !== e && e.contains(other)));
  if (dialogs.length) {
    const boxes = innermost(dialogs);
    if (state !== "confirm" || boxes.length !== 1) return state;
    const box = boxes[0], title = text(box);
    if (!/拉黑|加入黑名单/.test(title) || /取消拉黑|解除拉黑|移出黑名单|举报并拉黑/.test(title))
      return "manual";
    const buttons = all(box,'button,[role="button"],.semi-button').filter(e =>
      !e.disabled && e.getAttribute("aria-disabled") !== "true" &&
      /^(确定|确认|拉黑|确定拉黑|确认拉黑|加入黑名单)$/.test(text(e)));
    if (buttons.length !== 1) return state;
    buttons[0].click();
    return "result";
  }

  const header = all(document,'[data-e2e="user-info"],[data-e2e="user-detail-info"]')[0];
  if (!header) return state;
  const more = all(header,'[data-e2e="user-more"],[data-e2e="user-info-more"],[aria-label="更多"],[title="更多"]')[0]
    || all(header,'[aria-haspopup="menu"],.semi-dropdown-trigger').find(e => !text(e) || text(e)==="更多");
  if (!more) return state;
  const hover = () => more.dispatchEvent(new MouseEvent("mouseover",{bubbles:true}));
  if (state === "find") { hover(); return "hover"; }
  const menus = innermost(all(document,'.semi-dropdown-menu,[role="menu"],.semi-popover-content'));
  if (menus.length === 1) {
    const a = more.getBoundingClientRect(), b = menus[0].getBoundingClientRect();
    if (Math.max(a.left-b.right,b.left-a.right,a.top-b.bottom,b.top-a.bottom)>48) return "manual";
    const items = all(menus[0],'button,[role="menuitem"],li,span,div');
    const submitted = ["confirm","result","recheck","checking"].includes(state);
    if (items.some(e => /^(解除拉黑|取消拉黑|移出黑名单)$/.test(text(e))))
      return submitted ? "blocked" : "already";
    if (!submitted) {
      const block = innermost(items.filter(e => /^(拉黑|拉黑用户|加入黑名单)$/.test(text(e))));
      if (block.length === 1) { block[0].click(); return "confirm"; }
    }
  } else if (!menus.length && elapsed>=600) {
    if (state==="hover" && more.getAttribute("aria-expanded")!=="true") { more.click(); return "menu"; }
    if (state==="result" || (state==="confirm" && elapsed>3000)) { hover(); return "recheck"; }
    if (state==="recheck" && more.getAttribute("aria-expanded")!=="true") {
      more.click();
      return "checking";
    }
  }
  return state;
}
