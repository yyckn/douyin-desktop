(action, term) => {
  const box = document.querySelector('input[placeholder="搜索你收藏的作品"]');
  if (location.origin !== 'https://www.douyin.com' || location.pathname !== '/user/self' ||
      !document.querySelector('#semiTabfavorite_collection[aria-selected=true]') || !box)
    return {status:'waiting',rows:[]};
  const cards = [...document.querySelectorAll('ul[data-e2e="scroll-list"] a[href]')]
    .filter(a => a.getClientRects().length && /^\/(video|note)\/\d+/.test(a.pathname));
  const rows = cards.map(a=>({
    id:a.pathname.split('/')[2],title:a.innerText,cover:a.querySelector('img')?.currentSrc || ''
  }));
  if(action==='search'){
    box.focus();
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(box,term);
    box.dispatchEvent(new Event('input',{bubbles:true}));
    for (const type of ['keydown','keyup'])
      box.dispatchEvent(new KeyboardEvent(type,{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));
  }
  const last = cards.at(-1);
  const y = last?.getBoundingClientRect().top;
  if (action==='next') last?.scrollIntoView({block:'start',behavior:'instant'});
  return {rows,status:'ready',searching:box.value===term,
    moved:!!last && last.getBoundingClientRect().top < y};
}
