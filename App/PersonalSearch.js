(action, tab, term) => {
  const prompts = {post:"发布", like:"赞过", record:"观看", favorite_collection:"收藏"};
  const waiting = {status:"waiting", rows:[]};
  if(location.origin !== "https://www.douyin.com" || location.pathname !== "/user/self") return waiting;
  const text = document.body?.innerText || "";
  if(/请完成安全验证|请完成下列验证|拖动滑块完成/.test(text)) return {...waiting,status:"verify"};
  const box = document.querySelector('input[placeholder="搜索你'+prompts[tab]+'的作品"]');
  if (!box || !document.querySelector('#semiTab'+tab+'[aria-selected=true]'))
    return /登录后查看|登录后即可查看/.test(text) ? {...waiting,status:"login"} : waiting;
  const cards = [...document.querySelectorAll('ul[data-e2e="scroll-list"] a[href]')]
    .filter(a => a.getClientRects().length && a.origin === location.origin && /^\/(video|note)\/\d+/.test(a.pathname));
  const rows = cards.map(a=>{
    const img=a.querySelector("img"), parts=a.innerText.split("\n").map(x=>x.trim()).filter(Boolean);
    const count=parts[0]?.match(/^(\d+(?:\.\d+)?)(万|亿)?$/);
    const likes=count ? Math.round(Number(count[1])*({万:10000,亿:100000000}[count[2]]||1)) : -1;
    const cover=img?.currentSrc || img?.src || "";
    return {id:a.pathname.split("/")[2],desc:img?.alt?.trim() || parts.slice(count?1:0).join(" "),
      likes,cover:cover.startsWith("https://")?cover:""};
  });
  if(action==="search"){
    // Mark existing DOM nodes so the previous list cannot pass as search results.
    for(const a of cards) a.dataset.desktopBeforeSearch=a.pathname;
    box.dataset.desktopCount=String(cards.length);
    box.focus();
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,"value").set.call(box,term);
    box.dispatchEvent(new Event("input",{bubbles:true}));
    for(const type of ["keydown","keyup"])
      box.dispatchEvent(new KeyboardEvent(type,{key:"Enter",code:"Enter",keyCode:13,which:13,bubbles:true}));
    return {status:"submitted",rows:[]};
  }
  if(action==="next") cards.at(-1)?.scrollIntoView({block:"start",behavior:"instant"});
  const searching=box.value===term && term.length>0;
  const empty=searching && !cards.length && /暂无搜索结果|没有找到|未找到|暂无相关|没有相关|无搜索结果|搜不到|没有搜到|未搜到/.test(text);
  const changed=cards.length!==Number(box.dataset.desktopCount) || cards.some(a=>a.dataset.desktopBeforeSearch!==a.pathname);
  return {status:empty?"empty":"ready", searching, changed, rows};
}
