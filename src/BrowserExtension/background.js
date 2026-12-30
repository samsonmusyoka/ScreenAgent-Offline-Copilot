let socket = null;
let port = 17373;
let token = '';
let nextId = 1;
const pending = new Map();
chrome.runtime.onInstalled.addListener(() => chrome.storage.local.get(['port', 'token'], v => { port = v.port || 17373; token = v.token || ''; }));
chrome.storage.local.get(['port', 'token'], v => { port = v.port || 17373; token = v.token || ''; });
function connect() {
  if (socket && socket.readyState === WebSocket.OPEN) return;
  if (!token) return;
  socket = new WebSocket(`ws://127.0.0.1:${port}/ws?token=${encodeURIComponent(token)}`);
  socket.onopen = () => socket.send(JSON.stringify({ type: 'hello', data: { url: '', title: 'Extension connected' } }));
  socket.onmessage = event => {
    let message; try { message = JSON.parse(event.data); } catch { return; }
    if (message.type === 'command') execute(message);
    if (message.type === 'response') { const p = pending.get(message.id); if (p) { pending.delete(message.id); p.resolve(message); } }
  };
  socket.onclose = () => { for (const p of pending.values()) p.resolve({ ok: false, error: 'Bridge disconnected' }); pending.clear(); setTimeout(connect, 5000); };
}
function send(action, args = {}) {
  return new Promise(resolve => {
    if (!socket || socket.readyState !== WebSocket.OPEN) return resolve({ ok: false, error: 'Bridge not connected' });
    const id = String(nextId++); pending.set(id, { resolve }); socket.send(JSON.stringify({ type: 'command', id, action, args }));
    setTimeout(() => { if (pending.has(id)) { pending.delete(id); resolve({ ok: false, error: 'Command timed out' }); } }, 10000);
  });
}
async function execute(message) {
  const { action, args, id } = message;
  const tab = (await chrome.tabs.query({ active: true, currentWindow: true }))[0];
  const respond = data => socket && socket.readyState === WebSocket.OPEN && socket.send(JSON.stringify({ type: 'response', id, ok: true, data }));
  try {
    if (action === 'get_url') return respond(tab?.url || '');
    if (action === 'get_title') return respond(tab?.title || '');
    if (action === 'get_selection') { const r = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: () => String(window.getSelection()) }); return respond(r[0]?.result || ''); }
    if (action === 'get_dom_text') { const r = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: () => document.body?.innerText || '' }); return respond(r[0]?.result || ''); }
    if (action === 'get_page_info') return respond({ url: tab?.url, title: tab?.title });
    if (action === 'navigate') { await chrome.tabs.update(tab.id, { url: args.url }); return respond('navigated'); }
    if (action === 'click') { const r = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: text => { const e = [...document.querySelectorAll('button,a,[role=button]')].find(x => x.innerText?.trim() === text); if (e) { e.click(); return true; } return false; }, args: [args.text] }); return respond(r[0]?.result || false); }
    respond({ error: `Unsupported action: ${action}` });
  } catch (error) { socket?.send(JSON.stringify({ type: 'response', id, ok: false, error: String(error) })); }
}
chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => { connect(); send(message.action || 'get_url', message.args).then(sendResponse); return true; });
chrome.tabs.onUpdated.addListener((_id, change) => { if (change.url && socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ type: 'event', event: 'url_changed', data: { url: change.url } })); });
connect();
