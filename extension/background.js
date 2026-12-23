// Returns null if Downdraft took the link, otherwise the reason it did not.
async function send(url) {
  let problem;
  try {
    const reply = await chrome.runtime.sendNativeMessage('com.downdraft.app', { url });
    problem = reply.ok ? null : reply.error;
  } catch {
    problem = 'Downdraft is not installed, or needs to be installed again.';
  }
  await chrome.storage.session.set({ problem });
  await chrome.action.setBadgeText({ text: problem ? '!' : '' });
  return problem;
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({ id: 'send', title: 'Download with Downdraft', contexts: ['link', 'image', 'video', 'audio'],
    targetUrlPatterns: ['http://*/*', 'https://*/*'] });
});
chrome.contextMenus.onClicked.addListener(info => send(info.linkUrl || info.srcUrl));

chrome.downloads.onCreated.addListener(async item => {
  const { capture } = await chrome.storage.local.get('capture');
  const url = item.finalUrl || item.url;
  if (!capture || item.incognito || item.state !== 'in_progress' || !/^https?:/.test(url)) return;
  try {
    await chrome.downloads.pause(item.id);
  } catch {
    return; // already finished
  }
  // The browser only gives up its copy once Downdraft has the link.
  if (await send(url)) return chrome.downloads.resume(item.id);
  await chrome.downloads.cancel(item.id);
  await chrome.downloads.erase({ id: item.id });
});
