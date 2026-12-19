(url, state, elapsed, retryMenu=false) => {
  // Never continue on a redirected profile or press an unrelated confirmation.
  if (location.origin + location.pathname.replace(/\/$/, "") !== url) return "moved";
  const visible = e => e.getClientRects().length && getComputedStyle(e).visibility === "visible" &&
    !e.closest('[aria-hidden="true"],[hidden]');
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
  // The profile can render a custom confirmation card without dialog roles or
  // button elements. Match the warning and BOTH actions in one compact subtree.
  const compact = value => (value || "").replace(/[\s\u200b]/g,"");
  const confirmCard = /^拉黑后[，,]对方将无法搜索到你[，,]也不能给你发私信[。.]?(取消确认拉黑|确认拉黑取消)$/;
  const actions = 'button,[role="button"],div,span,a,strong,p';
  if (state === "confirm" && compact(document.body?.innerText).includes("确认拉黑")) {
    const labels = [...document.body.querySelectorAll(actions)]
      .filter(e => compact(e.textContent)==="确认拉黑" && visible(e));
    const targets = innermost(labels).filter(label => {
      for (let box=label.parentElement; box && box!==document.body; box=box.parentElement) {
        const content = compact(text(box));
        if (content.length>90) break;
        if (!confirmCard.test(content)) continue;
        if (!all(box,actions).some(e=>compact(text(e))==="取消")) return false;
        const button = label.closest('button,[role="button"]') || label;
        if (!box.contains(button) || button.disabled || button.closest('[aria-disabled="true"],[inert]')) return false;
        const rect = button.getBoundingClientRect();
        const hit = document.elementFromPoint((rect.left+rect.right)/2,(rect.top+rect.bottom)/2);
        return !!hit && (button.contains(hit) || (hit.contains(button) && compact(text(hit))==="确认拉黑"));
      }
      return false;
    });
    if (targets.length>1) return "manual";
    if (targets.length===1) {
      const button = targets[0].closest('button,[role="button"]') || targets[0];
      button.click();
      return "result";
    }
  }
  if (dialogs.length) {
    const boxes = innermost(dialogs);
    if (state !== "confirm" || boxes.length !== 1) return state;
    const box = boxes[0], title = text(box);
    if (!/拉黑|加入黑名单/.test(title) || /取消拉黑|解除拉黑|移出黑名单|举报并拉黑/.test(title))
      return "manual";
    if (confirmCard.test(compact(title))) return state;
    const buttons = all(box,'button,[role="button"],.semi-button').filter(e =>
      !e.disabled && e.getAttribute("aria-disabled") !== "true" &&
      /^(确定|确认|拉黑|确定拉黑|确认拉黑|加入黑名单)$/.test(text(e)));
    if (buttons.length !== 1) return state;
    buttons[0].click();
    return "result";
  }

  const header = all(document,'[data-e2e="user-info"],[data-e2e="user-detail-info"]')[0];
  if (!header) return state;
  // Douyin places the profile actions beside user-info. The ellipsis is an
  // unlabelled button inside an aria-haspopup="true" wrapper, next to Share.
  const details = all(document,'[data-e2e="user-detail"]');
  const profile = header.closest('[data-e2e="user-detail"]') || (details.length===1 ? details[0] : header);
  const labelled = all(profile,'[data-e2e="user-more"],[data-e2e="user-info-more"]');
  const dots = all(profile,'[aria-haspopup="true"] button,[aria-haspopup="menu"] button,button[aria-haspopup]')
    .filter(button => !text(button) && !button.closest('[data-e2e="user-share-container"]') &&
      [...button.querySelectorAll('svg[viewBox]')].some(svg =>
        svg.getAttribute("viewBox").trim().split(/[\s,]+/).join(" ") === "0 0 12 4"));
  const candidates = labelled.length ? labelled : dots.length ? dots :
    all(header,'[aria-label="更多"],[title="更多"],[aria-haspopup="menu"],.semi-dropdown-trigger')
      .filter(e => !text(e) || /^(更多|…|\.\.\.)$/.test(text(e)));
  if (candidates.length !== 1) return state;
  const more = candidates[0];
  const hover = () => more.dispatchEvent(new MouseEvent("mouseover",{bubbles:true}));
  if (state === "find") { hover(); return "hover"; }
  const expanded = () => more.closest('[aria-expanded]')?.getAttribute("aria-expanded")==="true";
  const a = more.getBoundingClientRect();
  const popups = innermost(all(document,'.semi-dropdown-menu,[role="menu"],.semi-popover-content'));
  const menus = popups.filter(menu => {
    const b = menu.getBoundingClientRect();
    return Math.max(a.left-b.right,b.left-a.right,a.top-b.bottom,b.top-a.bottom)<=48;
  });
  if (menus.length === 1) {
    const items = all(menus[0],'button,[role="menuitem"],li,span,div');
    const submitted = ["confirm","result","recheck","checking"].includes(state);
    if (items.some(e => /^(解除拉黑|取消拉黑|移出黑名单)$/.test(text(e))))
      return submitted ? "blocked" : "already";
    if (!submitted) {
      const block = innermost(items.filter(e => /^(拉黑|拉黑用户|加入黑名单)$/.test(text(e))));
      if (block.length === 1) { block[0].click(); return "confirm"; }
    }
  } else if (!menus.length && elapsed>=600) {
    // Semi mounts its popup offscreen before positioning it beside the trigger.
    // Clicking while it is being positioned can close an already opening menu.
    if (state==="hover" || state==="recheck") {
      if (!expanded() && !popups.length) more.click();
      return state==="hover" ? "menu" : "checking";
    }
    if (state==="result") { hover(); return "recheck"; }
    if (retryMenu && (state==="menu" || state==="checking")) hover();
  }
  return state;
}
