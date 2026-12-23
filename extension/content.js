(() => {
  const api = globalThis.browser || chrome;
  const seen = new WeakSet();
  const records = new Set();
  const HEX_COLOR = /^#[0-9a-f]{6}$/i;
  let accent = null;
  let pending = false;
  let tabFullscreen = false;
  let stopped = false, scanFrame, mutationObserver, scrollTimer, scrolling=false;
  const listeners = new AbortController();
  function onAccent(hex) {
    const channel = offset => {
      const value = parseInt(hex.slice(offset, offset + 2), 16) / 255;
      return value <= 0.03928 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
    };
    return 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5) > 0.1791 ? '#000' : '#fff';
  }
  function applyAccent(host) {
    if (!accent || !host.style.setProperty) return;
    host.style.setProperty('--win-accent-light', accent.light);
    host.style.setProperty('--win-accent-dark', accent.dark);
    host.style.setProperty('--win-on-accent-light', accent.onLight);
    host.style.setProperty('--win-on-accent-dark', accent.onDark);
  }
  function setAccent(value) {
    if (!value || !HEX_COLOR.test(value.light || '') || !HEX_COLOR.test(value.dark || '')) return;
    accent = {light: value.light, dark: value.dark, onLight: onAccent(value.light), onDark: onAccent(value.dark)};
    for (const record of records) applyAccent(record.host);
  }
  function onStorageChange(changes, area) {
    if (area === 'local' && changes.accent) setAccent(changes.accent.newValue);
  }
  const resizeObserver = new ResizeObserver(() => position());
  const intersectionObserver = new IntersectionObserver(entries => {
    for(const entry of entries){
      const record=[...records].find(value=>value.video===entry.target);
      if(record)record.intersection=entry;
    }
    position();
  },{threshold:[0,0.01]});
  const direct = value => { try { const u = new URL(value, location.href); return /^https?:$/.test(u.protocol) ? u.href : null; } catch { return null; } };
  const mediaIdentity = video => JSON.stringify([location.href,video.currentSrc||'',video.src||'',video.poster||'']);
  function shutdown() {
    if(stopped)return;
    stopped=true;
    listeners.abort();
    clearTimeout(scrollTimer);
    mutationObserver?.disconnect();resizeObserver.disconnect();intersectionObserver.disconnect();
    if(scanFrame!==undefined)cancelAnimationFrame(scanFrame);
    for(const record of records){record.sourceObserver?.disconnect();record.host.remove();}
    records.clear();
    try{api.runtime.onMessage.removeListener(onMessage);}catch{}
    try{api.storage?.onChanged?.removeListener?.(onStorageChange);}catch{}
  }
  function connected() {
    if(stopped)return false;
    try{if(api.runtime.id)return true;}catch{}
    shutdown();return false;
  }
  // sendMessage can throw synchronously after an extension reload, before a
  // caller's .catch exists. Always expose a promise and retire the stale script.
  async function send(message) {
    if(!connected())throw new Error('The extension was reloaded. Refresh this page to reconnect.');
    try{return await api.runtime.sendMessage(message);}
    catch(error){if(/extension context invalidated/i.test(error?.message||''))shutdown();throw error;}
  }
  function scan() {
    pending = false;
    if(!connected())return;
    for (const video of document.querySelectorAll('video')) {
      if (seen.has(video)) continue;
      seen.add(video);
      const host = document.createElement('div');
      host.style.cssText = 'position:fixed;z-index:2147483647;display:none;pointer-events:auto';
      applyAccent(host);
      const shadow = host.attachShadow({mode:'closed'});
      shadow.innerHTML = '<style>:host{--fg:rgba(0,0,0,.896);--fg2:rgba(0,0,0,.606);--fg3:rgba(0,0,0,.361);--accent:var(--win-accent-light,#005fb8);--accent-hover:color-mix(in srgb,var(--accent) 90%,transparent);--accent-press:color-mix(in srgb,var(--accent) 80%,transparent);--on-accent:var(--win-on-accent-light,#fff);--surface:rgba(252,252,252,.9);--stroke:rgba(0,0,0,.0578);--hover:rgba(0,0,0,.0373);--press:rgba(0,0,0,.0241);--focus:#000;font:14px/20px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;letter-spacing:normal;text-transform:none;text-align:left;color:var(--fg)}@media (prefers-color-scheme:dark){:host{--fg:#fff;--fg2:rgba(255,255,255,.786);--fg3:rgba(255,255,255,.363);--accent:var(--win-accent-dark,#60cdff);--on-accent:var(--win-on-accent-dark,#000);--surface:rgba(44,44,44,.92);--stroke:rgba(255,255,255,.0837);--hover:rgba(255,255,255,.0605);--press:rgba(255,255,255,.0419);--focus:#fff}}button{font:inherit;color:inherit;margin:0;cursor:default}button:focus-visible{outline:2px solid var(--focus);outline-offset:1px}svg{flex:none}.bar,.chooser{background:var(--surface);-webkit-backdrop-filter:blur(30px) saturate(125%);backdrop-filter:blur(30px) saturate(125%);border:1px solid var(--stroke);border-radius:8px;box-shadow:0 8px 16px rgba(0,0,0,.14),0 0 2px rgba(0,0,0,.12)}.bar{display:flex;align-items:center;gap:2px;padding:3px}.download{display:flex;align-items:center;gap:8px;height:32px;padding:0 10px 0 11px;border:0;border-radius:4px;background:var(--accent);color:var(--on-accent);font-weight:600;box-shadow:inset 0 -1px 0 rgba(0,0,0,.2)}.download svg{width:16px;height:16px}.download .chev{width:12px;height:12px;transition:transform 167ms cubic-bezier(0,0,0,1)}.download[aria-expanded=true] .chev{transform:rotate(180deg)}.download:hover{background:var(--accent-hover)}.download:active{background:var(--accent-press);box-shadow:none}.download:disabled{background:var(--hover);color:var(--fg3);box-shadow:none}.dismiss{display:grid;place-items:center;width:32px;height:32px;padding:0;border:0;border-radius:4px;background:transparent;color:var(--fg2)}.dismiss svg{width:12px;height:12px}.dismiss:hover{background:var(--hover);color:var(--fg)}.dismiss:active{background:var(--press)}.chooser{position:fixed;box-sizing:border-box;width:min(410px,calc(100vw - 10px));max-height:min(330px,55vh);overflow:auto;padding:4px;scrollbar-width:thin;scrollbar-color:var(--fg3) transparent;animation:open 167ms cubic-bezier(0,0,0,1)}@keyframes open{from{opacity:0;transform:translateY(-6px)}}.chooser p{margin:6px 12px 8px;font-size:12px;line-height:16px;color:var(--fg2)}.row{display:block;width:100%;padding:6px 12px;border:0;border-radius:4px;background:transparent;text-align:left;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.row:hover:not(:disabled),.row:focus-visible{background:var(--hover)}.row:focus-visible{outline-offset:-2px}.row:active:not(:disabled){background:var(--press);color:var(--fg2)}.row:disabled{color:var(--fg3)}@media (prefers-reduced-motion:reduce){.chooser{animation:none}.download .chev{transition:none}}@media (forced-colors:active){.bar,.chooser{border-color:CanvasText}.download{border:1px solid ButtonText}}</style><div class="bar"><button class="download" type="button"><svg viewBox="0 0 16 16" aria-hidden="true"><path d="M8 2.5v8M4.5 7.5 8 11l3.5-3.5M3 13.5h10" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg><span>Download this video</span><svg class="chev" viewBox="0 0 16 16" aria-hidden="true"><path d="M4 6l4 4 4-4" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg></button><button class="dismiss" type="button" title="Hide this download panel" aria-label="Hide this download panel"><svg viewBox="0 0 16 16" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg></button></div>';
      const button = shadow.querySelector('.download');
      const dismiss = shadow.querySelector('.dismiss');
      const record = {video, host, shadow, button, dismissed:false, identity:mediaIdentity(video)}; records.add(record);
      resizeObserver.observe(video);
      intersectionObserver.observe(video);
      document.documentElement.appendChild(host);
      button.setAttribute('aria-haspopup','menu');button.setAttribute('aria-expanded','false');
      const syncIdentity=()=>{
        const identity=mediaIdentity(video);if(identity===record.identity)return false;
        record.identity=identity;record.dismissed=false;closeChooser(record);return true;
      };
      const report = () => {
        syncIdentity();
        const urls = [video.currentSrc, video.src, ...Array.from(video.querySelectorAll('source'), source => source.src)].map(direct).filter(Boolean);
        if (urls.length) send({action:'remember', items: urls.map(url => ({url, title:document.title}))}).catch(() => {});
      };
      video.addEventListener('loadedmetadata', report, {signal:listeners.signal});
      record.sourceObserver=new MutationObserver(report);
      record.sourceObserver.observe(video,{attributes:true,attributeFilter:['src'],subtree:true,childList:true});
      report();if(stopped)return;
      dismiss.addEventListener('click',event=>{
        event.preventDefault();event.stopPropagation();
        record.dismissed=true;
        closeChooser(record);
        host.style.display='none';
      });
      button.addEventListener('click', async event => {
        event.preventDefault(); event.stopPropagation();
        const url = direct(video.currentSrc || video.src || video.querySelector('source')?.src);
        {
          const old = shadow.querySelector('.chooser'); if(old) { closeChooser(record); position(); return; }
          closeChoosers(record);
          const chooser=document.createElement('div'); chooser.className='chooser';chooser.setAttribute('role','menu');
          const hint=document.createElement('p'); hint.textContent='Checking available video formats…';
          chooser.append(hint); shadow.append(chooser);button.setAttribute('aria-expanded','true'); position();
          try {
            const result=await send({action:'listForFrame'});
            if(!result?.ok)throw new Error(result?.error||'Could not list video formats.');
            hint.textContent='Choose a format to download';
            const candidates=result?.items||[];
            const youtube=/(^|\.)youtube\.com$/.test(location.hostname);
            if(!youtube&&url&&!candidates.some(item=>item.url===url)) candidates.unshift({url,title:document.title});
            if (!candidates.length) { hint.textContent=result.notice || (youtube?'Play the video briefly, then reopen this menu. No complete video with audio has been captured yet.':'No direct media links detected. Play the video and try again.'); return; }
            const choices=globalThis.mediaChoices(candidates,{url,poster:video.poster});
            if(!choices.length){hint.textContent='No complete formats detected for this video yet. Play it briefly, then try again.';return;}
            choices.forEach((item,index)=>{
              const row=document.createElement('button');row.className='row';row.type='button';row.disabled=item.unsupported;row.setAttribute('role','menuitem');
              row.title=/https?:\/\//i.test(item.reason||'')?'':item.reason||'';
              const format=item.format||(/\.m3u8(?:[?#]|$)/i.test(item.url)?'HLS':/\.(mp4|webm|mp3|m4a|mov)(?:[?#]|$)/i.exec(item.url)?.[1]?.toUpperCase()||'Media');
              const title = item.asset ? `Video ${item.asset}` : item.title || document.title || 'Video';
              row.textContent = `${index+1}. ${item.quality || format} · ${format} · ${item.audioState}${item.bitrate ? ' · '+Math.round(item.bitrate/1000)+' kbps' : ''} — ${title}`;
              row.onclick=async event=>{
                event.preventDefault();event.stopPropagation();row.disabled=true;
                hint.textContent='Opening download options…';
                try{
                  const response=await send({action:'download',item:{...item,startNow:false}});
                  globalThis.awesomeMenuResult(response,{
                    accepted:()=>{closeChooser(record);position();},
                    rejected:message=>{hint.textContent=friendlyError(message);}
                  });
                }catch(error){hint.textContent=friendlyError(error.message);}
                row.disabled=!!item.unsupported;
              };chooser.append(row);
            });
            chooser.addEventListener('keydown',event=>{
              const rows=[...chooser.querySelectorAll('.row:not(:disabled)')];if(!rows.length)return;
              const current=rows.indexOf(shadow.activeElement||document.activeElement),last=rows.length-1;
              let next;if(event.key==='ArrowDown')next=current<0?0:(current+1)%rows.length;
              else if(event.key==='ArrowUp')next=current<0?last:(current-1+rows.length)%rows.length;
              else if(event.key==='Home')next=0;else if(event.key==='End')next=last;else return;
              event.preventDefault();event.stopPropagation();rows[next].focus();
            });
            chooser.querySelector('.row:not(:disabled)')?.focus();position();
          } catch(error) {hint.textContent=error.message;}
          return;
        }
      });
    }
    position();
  }
  function friendlyError(message) { return /native messaging host not found/i.test(message || '') ? 'Chrome cannot find the desktop connector. Open Awesome Downloader → Browser Integration → Refresh browsers, then reload this extension and page. Details: '+message : message; }
  function closeChooser(record,restoreFocus=false){
    const chooser=record.shadow.querySelector('.chooser');if(!chooser)return false;
    chooser.remove();record.button.setAttribute('aria-expanded','false');if(restoreFocus)record.button.focus();return true;
  }
  function closeChoosers(except,restoreFocus=false) {
    for(const record of records){
      if(record===except)continue;
      closeChooser(record,restoreFocus);
    }
    position();
  }
  function position() {
    if(!connected())return;
    for (const record of records) {
      if (!record.video.isConnected) { resizeObserver.unobserve(record.video); intersectionObserver.unobserve(record.video); record.sourceObserver.disconnect(); record.host.remove(); records.delete(record); continue; }
      const identity=mediaIdentity(record.video);if(identity!==record.identity){record.identity=identity;record.dismissed=false;closeChooser(record);}
      const rect = record.video.getBoundingClientRect(),intersection=record.intersection;
      const clipped=intersection?.intersectionRect;
      const visibleRect=clipped&&intersection.isIntersecting?clipped:rect;
      const visible = !document.fullscreenElement && !tabFullscreen && !scrolling && !record.dismissed && (!intersection||intersection.isIntersecting) && visibleRect.width > 100 && visibleRect.height > 60 && visibleRect.bottom > 0 && visibleRect.top < innerHeight && visibleRect.right > 0 && visibleRect.left < innerWidth;
      record.host.style.display = visible ? 'block' : 'none';
      if(!visible){closeChooser(record);continue;}
      const width = record.host.offsetWidth || 180, height = record.host.offsetHeight || 40;
      const above = visibleRect.top >= height + 6;
      record.host.style.top = `${Math.max(5, Math.min(innerHeight - height - 5,above ? visibleRect.top-height-4 : visibleRect.top+4))}px`;
      record.host.style.left = `${Math.max(5, Math.min(innerWidth - width - 5, visibleRect.right - width - 8))}px`;
      const chooser=record.shadow.querySelector('.chooser');
      if(chooser){
        const chooserWidth=Math.min(410,innerWidth-10), chooserHeight=Math.min(chooser.scrollHeight||330,Math.min(330,innerHeight*.55));
        const hostRect=record.host.getBoundingClientRect();
        chooser.style.left=`${Math.max(5,Math.min(innerWidth-chooserWidth-5,hostRect.right-chooserWidth))}px`;
        const below=hostRect.bottom+4, aboveMenu=hostRect.top-chooserHeight-4;
        chooser.style.top=`${below+chooserHeight<=innerHeight-5?below:Math.max(5,aboveMenu)}px`;
      }
    }
  }
  mutationObserver=new MutationObserver(() => { if (!stopped && !pending) { pending = true; scanFrame=requestAnimationFrame(scan); } });
  mutationObserver.observe(document.documentElement, {subtree:true, childList:true});
  document.addEventListener('pointerdown',event=>{
    const path=event.composedPath();
    const inside=[...records].find(record=>path.includes(record.host));
    if(!inside)closeChoosers();
  },{capture:true,signal:listeners.signal});
  document.addEventListener('keydown',event=>{if(event.key==='Escape')closeChoosers(undefined,true);},{capture:true,signal:listeners.signal});
  function onScroll(event) {
    // Scrolling the quality list itself must remain usable.
    if(event?.composedPath?.().some(node=>[...records].some(record=>node===record.host)))return;
    scrolling=true;closeChoosers();clearTimeout(scrollTimer);
    scrollTimer=setTimeout(()=>{scrolling=false;position();},140);
  }
  addEventListener('scroll', onScroll, {capture:true,signal:listeners.signal}); addEventListener('resize', position, {signal:listeners.signal});addEventListener('popstate',position,{signal:listeners.signal});addEventListener('hashchange',position,{signal:listeners.signal}); document.addEventListener('fullscreenchange',onFullscreenChange,{signal:listeners.signal});document.addEventListener('yt-navigate-finish',position,{signal:listeners.signal});
  // An iframe is not told when an enclosing page makes the element around it fullscreen. The top document always knows, so
  // it tells the other frames through the background. F11 fires no fullscreenchange.
  function onFullscreenChange() {
    position();
    if(globalThis.top===globalThis.window)send({action:'fullscreen',on:!!document.fullscreenElement}).catch(()=>{});
  }
  function onMessage(message, sender, respond) {
    if (message.action === 'fullscreen' && sender.id === api.runtime.id) { tabFullscreen=message.on;position();return; }
    if (!connected() || sender.id !== api.runtime.id || message.action !== 'collectLinks') return;
    const items = Array.from(document.querySelectorAll('a[href]')).slice(0, 1000).map(a => ({url:direct(a.href), title:a.textContent.trim()})).filter(item => item.url);
    send({action:'remember', items:items.slice(0, 100)}).then(respond,error=>{try{respond({ok:false,error:error.message});}catch{}}).catch(()=>{});
    return true;
  }
  api.runtime.onMessage.addListener(onMessage);
  api.storage?.onChanged?.addListener?.(onStorageChange);
  try{api.storage?.local?.get?.('accent')?.then(data=>{if(!stopped)setAccent(data?.accent);},()=>{});}catch{}
  scan();
})();
