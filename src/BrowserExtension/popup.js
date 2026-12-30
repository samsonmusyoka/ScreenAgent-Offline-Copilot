chrome.storage.local.get(['port','token'], v => { document.getElementById('port').value = v.port || 17373; document.getElementById('token').value = v.token || ''; });
document.getElementById('save').onclick = () => {
  const port = Number(document.getElementById('port').value); const token = document.getElementById('token').value.trim();
  chrome.storage.local.set({ port, token }, () => { document.getElementById('status').textContent = 'Saved. Open or restart ScreenAgent, then wait for the bridge to reconnect.'; chrome.runtime.reload(); });
};
