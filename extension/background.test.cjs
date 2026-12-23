const test=require('node:test');
const assert=require('node:assert/strict');
const vm=require('node:vm');
const fs=require('node:fs');
const path=require('node:path');
function harness({initialData={},webRequest={},nativeReply,downloads={}}={}){
  const events={},specs={},nativeRequests=[],downloadCalls=[];
  const event=name=>({addListener(fn,filter,spec){events[name]=fn;specs[name]=spec;}});
  const data=structuredClone(initialData);
  const storage={async get(key){if(Array.isArray(key)){const out={};for(const k of key)out[k]=data[k];return structuredClone(out);}return structuredClone({[key]:data[key]});},async set(value){const changes={};for(const [k,v] of Object.entries(value)){changes[k]={oldValue:data[k],newValue:v};data[k]=structuredClone(v);}events.storageChanged?.(changes,'local');},async remove(key){delete data[key];}};
  const browser={runtime:{id:'extension-id',onMessage:event('message'),onInstalled:event('installed'),onStartup:event('startup'),async sendNativeMessage(host,payload){nativeRequests.push(structuredClone(payload));return nativeReply?nativeReply(payload):{ok:true};}},storage:{session:storage,local:storage,onChanged:event('storageChanged')},webRequest:{...webRequest,onHeadersReceived:event('response'),onBeforeRequest:event('beforeRequest'),onBeforeSendHeaders:event('requestHeaders')},downloads:{onCreated:event('download'),...(downloads.holdsFilename?{onDeterminingFilename:event('determiningFilename')}:{}),async pause(id){downloadCalls.push(['pause',id]);if(downloads.pause)return downloads.pause(id);},async cancel(id){downloadCalls.push(['cancel',id]);},async erase(query){downloadCalls.push(['erase',query.id]);},async resume(id){downloadCalls.push(['resume',id]);},...(downloads.search?{search:downloads.search}:{})},tabs:{onRemoved:event('removed'),onUpdated:event('updated')},windows:{WINDOW_ID_NONE:-1,onFocusChanged:event('focusChanged')},contextMenus:{onClicked:event('context'),async removeAll(){},create(){}},action:{async setBadgeText(){}}};
  browser.tabs.sendMessage=async()=>({ok:true});
  vm.runInNewContext(fs.readFileSync(path.join(__dirname,'background.js'),'utf8'),{browser,URL,URLSearchParams,Uint8Array,btoa:value=>Buffer.from(value,'binary').toString('base64'),youtubeMedia:require('./youtube-media.js')});
  return {browser,events,specs,data,nativeRequests,downloadCalls,request(message,sender){return new Promise(resolve=>{const accepted=events.message(message,sender,resolve);if(accepted!==true)resolve(undefined);});}};
}
test('video selection forwards explicit one-click download intent',async()=>{
  const h=harness(),sender={id:'extension-id',tab:{id:3}};
  await h.request({action:'download',item:{url:'https://example.com/video.mp4',startNow:true}},sender);
  assert.equal(h.nativeRequests[0].startNow,true);
  await h.request({action:'download',item:{url:'https://example.com/video.mp4'}},sender);
  assert.equal(h.nativeRequests[1].startNow,false);
});
test('YouTube menu uses captured player formats without a desktop discovery request',async()=>{
 const h=harness(),sender={id:'extension-id',tab:{id:7,url:'https://www.youtube.com/watch?v=wLdZWyLOJCI'}};
 const base='https://r1.googlevideo.com/videoplayback?id=asset&expire=9999999999&itag=';
 await h.request({action:'playerResponse',data:{videoId:'wLdZWyLOJCI',title:'Captured',formats:[{itag:137,url:base+137,mimeType:'video/mp4',height:1080},{itag:140,url:base+140,mimeType:'audio/mp4'}]}},sender);
 const result=await h.request({action:'listForFrame'},sender);
 assert.equal(result.items[0].audioUrl,base+140);assert.equal(h.nativeRequests.length,0);
 await h.request({action:'download',item:{...result.items[0],startNow:true}},sender);
 assert.equal(h.nativeRequests[0].url,base+137);assert.equal(h.nativeRequests[0].audioUrl,base+140);
 const other=await h.request({action:'listForFrame'},{...sender,tab:{...sender.tab,url:'https://www.youtube.com/watch?v=abcdefghijk'}});
 assert.equal(other.items.length,0);
});
test('captured SABR request context is handed to the desktop with the selected tracks',async()=>{
 const h=harness(),sender={id:'extension-id',tab:{id:8,url:'https://www.youtube.com/watch?v=wLdZWyLOJCI'}};
 const stream='https://r1.googlevideo.com/videoplayback?id=asset&sabr=1&expire=9999999999';
 await h.request({action:'playerResponse',data:{videoId:'wLdZWyLOJCI',title:'Captured',sabr:true,sabrUrl:stream,ustreamerConfig:'AQID',clientName:1,clientVersion:'2.20261022.00.00',formats:[
  {itag:137,mimeType:'video/mp4; codecs="avc1"',height:1080,qualityLabel:'1080p',bitrate:3000000,lastModified:'1',approxDurationMs:'10000'},
  {itag:140,mimeType:'audio/mp4; codecs="mp4a.40.2"',audioQuality:'AUDIO_QUALITY_MEDIUM',bitrate:128000,lastModified:'1',approxDurationMs:'10000'}
 ]}},sender);
 h.events.beforeRequest({requestId:'success',tabId:8,url:stream,requestBody:{raw:[{bytes:Uint8Array.from([1,2,3]).buffer}]}});
 h.events.response({requestId:'success',tabId:8,url:stream,statusCode:200,type:'xmlhttprequest',responseHeaders:[{name:'Content-Type',value:'application/vnd.yt-ump'}]});
 // A later in-flight or rejected request must not replace the successful body.
 h.events.beforeRequest({requestId:'pending',tabId:8,url:stream+'&seq=2',requestBody:{raw:[{bytes:Uint8Array.from([4,5,6]).buffer}]}});
 const item=(await h.request({action:'listForFrame'},sender)).items.find(value=>value.quality==='1080p');assert.ok(item);
 await h.request({action:'download',item:{...item,startNow:true}},sender);
 assert.equal(h.nativeRequests[0].sabr.videoItag,137);assert.equal(h.nativeRequests[0].sabr.audioItag,140);assert.equal(h.nativeRequests[0].sabr.requestBody,'AQID');
 assert.deepEqual(h.nativeRequests[0].sabr.formats.map(value=>value.itag),[137,140]);
 assert.ok(Buffer.byteLength(JSON.stringify(h.nativeRequests[0]))<1048576);
 assert.equal(h.nativeRequests[0].sabr.serverAbrStreamingUrl,stream);
 h.events.response({requestId:'pending',tabId:8,url:stream+'&seq=2',statusCode:403});
 await h.request({action:'download',item:{...item,startNow:true}},sender);
 assert.equal(h.nativeRequests[1].sabr.requestBody,'AQID');
 h.events.updated(8,{status:'loading'});
 const rejected=await h.request({action:'download',item:{...item,startNow:true}},sender);
 assert.equal(rejected.ok,false);assert.equal(h.nativeRequests.length,2);
});
test('large YouTube format catalogs stay below the native messaging limit',async()=>{
 const h=harness(),sender={id:'extension-id',tab:{id:18,url:'https://www.youtube.com/watch?v=wLdZWyLOJCI'}};
 const stream='https://r1.googlevideo.com/videoplayback?id=asset&sabr=1&expire=9999999999';
 const formats=Array.from({length:148},(_,index)=>({itag:2000+index,mimeType:'video/mp4; codecs="avc1"',height:144,qualityLabel:'144p',bitrate:100000,lastModified:'1',approxDurationMs:'10000',sourceUrl:'https://example.com/'+('x'.repeat(12000))+index}));
 formats.push({itag:137,mimeType:'video/mp4; codecs="avc1"',height:1080,qualityLabel:'1080p',bitrate:3000000,lastModified:'1',approxDurationMs:'10000'},{itag:140,mimeType:'audio/mp4; codecs="mp4a.40.2"',audioQuality:'AUDIO_QUALITY_MEDIUM',bitrate:128000,lastModified:'1',approxDurationMs:'10000'});
 await h.request({action:'playerResponse',data:{videoId:'wLdZWyLOJCI',title:'Captured',sabr:true,ustreamerConfig:'AQID',clientName:1,clientVersion:'2.20261022.00.00',formats}},sender);
 h.events.beforeRequest({requestId:'large',tabId:18,url:stream,requestBody:{raw:[{bytes:new Uint8Array(200000).buffer}]}});
 h.events.response({requestId:'large',tabId:18,url:stream,statusCode:200,type:'xmlhttprequest',responseHeaders:[]});
 const item=(await h.request({action:'listForFrame'},sender)).items.find(value=>value.quality==='1080p');
 await h.request({action:'download',item:{...item,startNow:true}},sender);
 assert.deepEqual(h.nativeRequests[0].sabr.formats.map(value=>value.itag),[137,140]);
 assert.ok(Buffer.byteLength(JSON.stringify(h.nativeRequests[0]))<1048576);
});
test('captured YouTube session survives a service worker restart',async()=>{
 const sender={id:'extension-id',tab:{id:28,url:'https://www.youtube.com/watch?v=wLdZWyLOJCI'}},stream='https://r1.googlevideo.com/videoplayback?id=asset&sabr=1&expire=9999999999';
 const player={videoId:'wLdZWyLOJCI',title:'Captured',sabr:true,ustreamerConfig:'AQID',clientName:1,clientVersion:'2.20261022.00.00',formats:[{itag:137,mimeType:'video/mp4; codecs="avc1"',height:1080,qualityLabel:'1080p',bitrate:3000000,lastModified:'1',approxDurationMs:'10000'},{itag:140,mimeType:'audio/mp4; codecs="mp4a.40.2"',audioQuality:'AUDIO_QUALITY_MEDIUM',bitrate:128000,lastModified:'1',approxDurationMs:'10000'}]};
 const first=harness();await first.request({action:'playerResponse',data:player},sender);
 first.events.beforeRequest({requestId:'persist',tabId:28,url:stream,requestBody:{raw:[{bytes:Uint8Array.from([1,2,3]).buffer}]}});
 first.events.response({requestId:'persist',tabId:28,url:stream,statusCode:200,type:'xmlhttprequest',responseHeaders:[]});
 await new Promise(resolve=>setImmediate(resolve));
 const restarted=harness({initialData:first.data});await restarted.request({action:'playerResponse',data:player},sender);
 const item=(await restarted.request({action:'listForFrame'},sender)).items.find(value=>value.quality==='1080p');assert.ok(item);
 await restarted.request({action:'download',item:{...item,startNow:true}},sender);
 assert.equal(restarted.nativeRequests[0].sabr.requestBody,'AQID');
});
test('SABR choices are hidden until the browser captures a usable session',async()=>{
 const h=harness(),sender={id:'extension-id',tab:{id:29,url:'https://www.youtube.com/watch?v=wLdZWyLOJCI'}};
 await h.request({action:'playerResponse',data:{videoId:'wLdZWyLOJCI',title:'Captured',sabr:true,sabrUrl:'https://r1.googlevideo.com/videoplayback?id=asset&sabr=1&expire=9999999999',ustreamerConfig:'AQID',clientName:1,clientVersion:'2.20261022.00.00',formats:[{itag:137,mimeType:'video/mp4',height:1080,qualityLabel:'1080p',bitrate:3000000},{itag:140,mimeType:'audio/mp4',bitrate:128000}]}},sender);
 const result=await h.request({action:'listForFrame'},sender);assert.equal(result.items.length,0);assert.match(result.notice,/captured/i);
});
test('browser HTTP(S) downloads are intercepted, forwarded with headers, and canceled in the browser',async()=>{
 const h=harness();
 const url='https://cdn.example.com/releases/app-setup.exe';
 h.events.requestHeaders({tabId:-1,url,method:'GET',requestHeaders:[{name:'Cookie',value:'auth=secret'},{name:'Referer',value:'https://example.com/download'}]});
 h.events.download({id:42,url:'https://example.com/latest',finalUrl:url,filename:'C:\\Users\\test\\Downloads\\app-setup.exe',referrer:'https://example.com/page',state:'in_progress'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.equal(h.nativeRequests.length,1);
 assert.equal(h.nativeRequests[0].url,url);
 assert.equal(h.nativeRequests[0].filename,'app-setup.exe');
 assert.equal(h.nativeRequests[0].referer,'https://example.com/download');
 assert.equal(h.nativeRequests[0].requestHeaders.cookie,'auth=secret');
 assert.equal(h.nativeRequests[0].startNow,false);
 assert.deepEqual(h.downloadCalls,[['pause',42],['cancel',42],['erase',42]]);
});
test('non-HTTP, POST, completed, and disabled downloads stay in the browser',async()=>{
 const h=harness();
 h.events.download({id:1,url:'blob:https://example.com/123',state:'in_progress'});
 h.events.download({id:2,url:'data:text/plain;base64,aGk=',state:'in_progress'});
 h.events.download({id:3,url:'https://example.com/old.zip',state:'complete'});
 h.events.requestHeaders({tabId:5,url:'https://example.com/export',method:'POST',requestHeaders:[]});
 h.events.download({id:4,url:'https://example.com/export',state:'in_progress'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.equal(h.nativeRequests.length,0);
 assert.equal(h.downloadCalls.length,0);
 // Turning off the toggle lets ordinary downloads stay in the browser.
 h.events.storageChanged({interceptDownloads:{newValue:false}},'local');
 h.events.download({id:5,url:'https://example.com/file.zip',state:'in_progress'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.equal(h.nativeRequests.length,0);
 assert.equal(h.downloadCalls.length,0);
});
test('browser download resumes automatically if the desktop app fails to accept it',async()=>{
 const h=harness({nativeReply:()=>({ok:false,error:'Desktop unavailable'})});
 h.events.download({id:77,url:'https://example.com/archive.zip',state:'in_progress'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.equal(h.nativeRequests.length,1);
 assert.deepEqual(h.downloadCalls,[['pause',77],['resume',77]]);
 assert.equal(h.data.lastError,'Desktop unavailable');
});
test('Save image/page as and already-finished browser downloads never trigger a duplicate download',async()=>{
 const h=harness();
 h.events.download({id:81,url:'https://cdn.example.com/photo',mime:'image/jpeg',state:'in_progress'});
 h.events.download({id:82,url:'https://cdn.example.com/pic.png',state:'in_progress'});
 h.events.download({id:83,url:'https://example.com/article',mime:'text/html',state:'in_progress'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.equal(h.nativeRequests.length,0);
 assert.equal(h.downloadCalls.length,0);
 // If the browser already completed a tiny/cached download before pause(), do not also send it to Awesome Downloader.
 const raced=harness({downloads:{pause:async()=>{throw new Error('Download must be in progress');}}});
 raced.events.download({id:84,url:'https://example.com/small.bin',state:'in_progress'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.equal(raced.nativeRequests.length,0);
 assert.deepEqual(raced.downloadCalls,[['pause',84]]);
});
test('Chromium holds the Save As prompt until the desktop answers, and prompts only when it declines',async()=>{
 const run=async(item,options={})=>{
  const h=harness({...options,downloads:{holdsFilename:true}});let suggested=0;
  if(options.toggle!==undefined)h.events.storageChanged({interceptDownloads:{newValue:options.toggle}},'local');
  const held=h.events.determiningFilename({id:90,state:'in_progress',...item},()=>{suggested++;})===true;
  const beforeReply=suggested;
  await new Promise(resolve=>setImmediate(resolve));
  // Chromium suggests by itself when the listener does not hold the download.
  return {h,held,beforeReply,browserPrompts:!held||suggested===1,suggested};
 };
 const zip={url:'https://example.com/a.zip',filename:'a.zip',mime:'application/zip'};
 const taken=await run(zip);
 assert.equal(taken.h.events.download,undefined);
 assert.equal(taken.held,true);assert.equal(taken.beforeReply,0);assert.equal(taken.browserPrompts,false);
 assert.equal(taken.h.nativeRequests[0].filename,'a.zip');
 assert.deepEqual(taken.h.downloadCalls,[['cancel',90],['erase',90]]);
 const declined=await run(zip,{nativeReply:()=>({ok:false,error:'Desktop unavailable'})});
 assert.equal(declined.suggested,1);assert.deepEqual(declined.h.downloadCalls,[]);
 const disabled=await run(zip,{initialData:{interceptDownloads:false}});
 assert.equal(disabled.browserPrompts,true);assert.equal(disabled.h.nativeRequests.length,0);
 for(const item of [{url:'blob:https://example.com/1'},{url:'https://example.com/photo',mime:'image/jpeg'}]){
  const left=await run(item);
  assert.equal(left.held,false);assert.equal(left.h.nativeRequests.length,0);
 }
});
test('top-frame fullscreen changes are relayed to every frame of that tab only',async()=>{
 const h=harness(),sent=[];h.browser.tabs.sendMessage=async(...args)=>{sent.push(args);};
 await h.request({action:'fullscreen',on:true},{id:'extension-id',tab:{id:3}});
 assert.deepEqual(structuredClone(sent),[[3,{action:'fullscreen',on:true}]]);
});
test('explicit context-menu downloads still hand off exactly once',async()=>{
 const h=harness();
 await h.events.context({menuItemId:'awesome-link',linkUrl:'https://example.com/file.bin'},{id:3,url:'https://example.com/downloads'});
 assert.equal(h.nativeRequests.length,1);
 assert.equal(h.nativeRequests[0].url,'https://example.com/file.bin');
 assert.equal(h.nativeRequests[0].referer,'https://example.com/downloads');
});

test('observing a video-only leaf never erases its master audio pairing',async()=>{
  const h=harness(),sender={id:'extension-id',tab:{id:3}};
  const url='https://example.com/video.m3u8';
  await h.request({action:'remember',items:[{url,format:'HLS',quality:'720p',audioUrl:'https://example.com/audio.m3u8',masterUrl:'https://example.com/master.m3u8',codecs:'avc1,mp4a'}]},sender);
  await h.request({action:'remember',items:[{url,format:'HLS'}]},sender);
  const item=(await h.request({action:'listForFrame'},sender)).items[0];
  assert.equal(item.audioUrl,'https://example.com/audio.m3u8');
  assert.equal(item.masterUrl,'https://example.com/master.m3u8');
});
test('frame list is restricted to its sender tab and excludes non-media links',async()=>{
  const h=harness();
  await h.request({action:'remember',items:[{url:'https://example.com/a.mp4'},{url:'https://example.com/page'},{url:'https://example.com/a.mpd'}]},{id:'extension-id',tab:{id:3}});
  await h.request({action:'remember',items:[{url:'https://private.example/other.mp4'}]},{id:'extension-id',tab:{id:4}});
  const result=await h.request({action:'listForFrame',tabId:4},{id:'extension-id',tab:{id:3}});
  assert.equal(result.items.length,2); assert.equal(result.items[0].url,'https://example.com/a.mp4'); assert.equal(result.items[1].unsupported,true);
  assert.equal(await h.request({action:'listForFrame'},{id:'foreign',tab:{id:3}}),undefined);
  assert.equal((await h.request({action:'listForFrame'},{id:'extension-id'})).ok,false);
});

test('request credentials stay out of storage and cannot cross tab or URL boundaries',async()=>{
  const h=harness(),url='https://example.com/video.mp4';
  h.events.requestHeaders({tabId:3,url,requestHeaders:[{name:'Cookie',value:'session=test-only'}]});
  await h.request({action:'download',item:{url}},{id:'extension-id',tab:{id:3}});
  assert.equal(h.nativeRequests[0].requestHeaders.cookie,'session=test-only');
  await h.request({action:'download',item:{url}},{id:'extension-id',tab:{id:4}});
  assert.equal(h.nativeRequests[1].requestHeaders,undefined);
  assert.equal(JSON.stringify(h.data).includes('session=test-only'),false);
  h.events.updated(3,{status:'loading'});
  await h.request({action:'download',item:{url}},{id:'extension-id',tab:{id:3}});
  assert.equal(h.nativeRequests[2].requestHeaders,undefined);
});
test('Chromium is asked for extraHeaders so the captured cookie reaches the desktop',async()=>{
  // Like Chromium: `browser` is defined, and Cookie is only visible when extraHeaders was requested.
  const h=harness({webRequest:{OnBeforeSendHeadersOptions:{EXTRA_HEADERS:'extraHeaders'}}}),url='https://example.com/private.mp4';
  const visible=h.specs.requestHeaders.includes('extraHeaders')?[{name:'Cookie',value:'session=test-only'}]:[];
  h.events.requestHeaders({tabId:3,url,requestHeaders:[{name:'User-Agent',value:'Test'},...visible]});
  await h.request({action:'download',item:{url}},{id:'extension-id',tab:{id:3}});
  assert.equal(h.nativeRequests[0].requestHeaders.cookie,'session=test-only');
  assert.deepEqual([...harness().specs.requestHeaders],['requestHeaders']);
});

test('individual HLS media fragments are not listed as complete videos',async()=>{
  const h=harness(),sender={id:'extension-id',tab:{id:3}};
  await h.request({action:'remember',items:['a.m4s','a.ts','init.mp4','movie.mp4'].map(name=>({url:'https://example.com/'+name}))},sender);
  const result=await h.request({action:'listForFrame'},sender);
  assert.equal(result.items.length,1);assert.equal(result.items[0].url,'https://example.com/movie.mp4');
});
test('media cache is bounded, deduplicated, and cleared on navigation',async()=>{
  const h=harness(),sender={id:'extension-id',tab:{id:9}};
  const items=Array.from({length:120},(_,i)=>({url:`https://example.com/${i}.mp4`}));
  await h.request({action:'remember',items:items.slice(0,80)},sender);
  await h.request({action:'remember',items:items.slice(60)},sender);
  let result=await h.request({action:'listForFrame'},sender);
  assert.equal(result.items.length,100); assert.equal(new Set(result.items.map(i=>i.url)).size,100);
  h.events.updated(9,{status:'loading'});
  result=await h.request({action:'listForFrame'},sender); assert.equal(result.items.length,0);
});
test('Windows accent palette is fetched, cached, and survives native host errors',async()=>{
  let reply={ok:true,light:'#CF0000',dark:'#FF6748'};
  const h=harness({nativeReply:()=>reply}),sender={id:'extension-id'};
  const first=await h.request({action:'accent'},sender);
  assert.deepEqual(structuredClone(first),{ok:true,accent:{light:'#cf0000',dark:'#ff6748'}});
  assert.deepEqual(structuredClone(h.data.accent),{light:'#cf0000',dark:'#ff6748'});
  assert.equal(h.nativeRequests.length,1);
  // Cached within TTL: no second native call.
  const cached=await h.request({action:'accent'},sender);
  assert.deepEqual(structuredClone(cached),{ok:true,accent:{light:'#cf0000',dark:'#ff6748'}});
  assert.equal(h.nativeRequests.length,1);
  // Forced refresh picks up a changed Windows accent color.
  reply={ok:true,light:'#107C10',dark:'#6CCB5F'};
  const refreshed=await h.request({action:'accent',refresh:true},sender);
  assert.deepEqual(structuredClone(refreshed),{ok:true,accent:{light:'#107c10',dark:'#6ccb5f'}});
  assert.deepEqual(structuredClone(h.data.accent),{light:'#107c10',dark:'#6ccb5f'});
  assert.equal(h.nativeRequests.length,2);
  // If the native host is unavailable, fall back to the last known accent without erroring.
  reply={ok:false,error:'Native host unavailable'};
  const fallback=await h.request({action:'accent',refresh:true},sender);
  assert.deepEqual(structuredClone(fallback),{ok:true,accent:{light:'#107c10',dark:'#6ccb5f'}});
});
