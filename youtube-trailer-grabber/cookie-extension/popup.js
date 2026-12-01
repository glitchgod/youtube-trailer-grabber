// Reads the youtube.com cookies of the window the popup was opened from (normal or private) and saves them
// in the Netscape cookies.txt format that yt-dlp reads. Nothing is sent anywhere.
const AUTH = ['LOGIN_INFO', 'SID', 'SAPISID', '__Secure-1PSID', '__Secure-3PSID'];

function toNetscape(cookies) {
  const lines = ['# Netscape HTTP Cookie File', '# Saved by YouTube Cookie Saver for YouTube Trailer Grabber', ''];
  for (const c of cookies) {
    const domain = c.hostOnly ? c.domain : (c.domain.startsWith('.') ? c.domain : '.' + c.domain);
    const sub = domain.startsWith('.') ? 'TRUE' : 'FALSE';
    const expiry = c.session || !c.expirationDate ? 0 : Math.floor(c.expirationDate);
    const value = String(c.value).replace(/[\t\r\n]/g, '');
    lines.push([(c.httpOnly ? '#HttpOnly_' : '') + domain, sub, c.path || '/', c.secure ? 'TRUE' : 'FALSE', expiry, c.name, value].join('\t'));
  }
  return lines.join('\n') + '\n';
}

async function currentStoreId() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab) return undefined;
  const stores = await chrome.cookies.getAllCookieStores();
  const store = stores.find(s => s.tabIds.includes(tab.id));
  return store ? store.id : undefined;
}

async function youtubeCookies() {
  const storeId = await currentStoreId();
  const all = await chrome.cookies.getAll(storeId ? { domain: 'youtube.com', storeId } : { domain: 'youtube.com' });
  return all.filter(c => c.domain.replace(/^\./, '').endsWith('youtube.com'));
}

async function init() {
  const state = document.getElementById('state');
  const btn = document.getElementById('save');
  let cookies = [];
  try {
    cookies = await youtubeCookies();
  } catch (e) {
    state.innerHTML = '<span class="no">Could not read cookies: ' + String(e.message || e) + '</span>';
    return;
  }
  const signedIn = cookies.some(c => AUTH.includes(c.name));
  if (!cookies.length) state.innerHTML = '<span class="no">No YouTube cookies in this window.</span> Open youtube.com and sign in first.';
  else if (!signedIn) state.innerHTML = '<span class="no">Not signed in to YouTube in this window.</span> ' + cookies.length + ' cookies found; sign in first.';
  else state.innerHTML = '<span class="ok">Signed in to YouTube.</span> ' + cookies.length + ' cookies ready.';
  btn.disabled = !cookies.length;
  btn.addEventListener('click', async () => {
    const text = toNetscape(cookies);
    const url = 'data:text/plain;charset=utf-8,' + encodeURIComponent(text);
    try {
      await chrome.downloads.download({ url, filename: 'cookies.txt', saveAs: true, conflictAction: 'uniquify' });
      document.getElementById('result').innerHTML = '<span class="ok">Saved.</span> Now close the private window without signing out.';
    } catch (e) {
      document.getElementById('result').innerHTML = '<span class="no">Could not save: ' + String(e.message || e) + '</span>';
    }
  });
}

if (typeof module !== 'undefined') module.exports = { toNetscape };
else init();
