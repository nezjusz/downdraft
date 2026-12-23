const box = document.getElementById('capture');
chrome.storage.local.get('capture').then(({ capture }) => { box.checked = !!capture; });
box.addEventListener('change', () => chrome.storage.local.set({ capture: box.checked }));
chrome.storage.session.get('problem').then(({ problem }) => {
  if (problem) document.getElementById('problem').textContent = 'Last link not sent: ' + problem;
  chrome.action.setBadgeText({ text: '' });
});
