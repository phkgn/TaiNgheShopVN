// TaiNgheVN customer chat widget (SignalR + polling fallback)
(function () {
  var fab = document.getElementById('chatFab');
  if (!fab || typeof signalR === 'undefined') return;
  var panel = document.getElementById('chatPanel');
  var box = document.getElementById('chatMessages');
  var input = document.getElementById('chatInput');
  var badge = document.getElementById('chatFabBadge');
  var lastId = 0, opened = false, unread = 0, conn = null;

  function esc(s) { return String(s ?? '').replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function scroll() { box.scrollTop = box.scrollHeight; }
  function render(m) {
    var mine = !!m.isMine;
    var wrap = document.createElement('div');
    wrap.className = 'mb-2' + (mine ? ' text-end' : '');
    wrap.innerHTML = '<span class="d-inline-block px-2 py-1 rounded" style="max-width:85%;font-size:0.88rem;' + (mine ? 'background:var(--primary);color:#fff;' : 'background:var(--surface);border:1px solid var(--border);') + '">' + esc(m.message) + '</span>'
      + '<div><small class="text-muted">' + esc(m.time || '') + '</small></div>';
    box.appendChild(wrap);
  }
  function setBadge() {
    if (!badge) return;
    if (unread > 0) { badge.textContent = unread > 9 ? '9+' : unread; badge.classList.remove('d-none'); }
    else badge.classList.add('d-none');
  }
  function markRead() { if (conn && conn.state === signalR.HubConnectionState.Connected) conn.invoke('MarkRead', '').catch(function () {}); }

  fetch('/Chat/History').then(function (r) { return r.json(); }).then(function (items) {
    items.forEach(function (m) { render(m); lastId = Math.max(lastId, m.id); });
    scroll();
    startConn();
  }).catch(function () { startConn(); });

  function startConn() {
    conn = new signalR.HubConnectionBuilder().withUrl('/hubs/chat').withAutomaticReconnect().build();
    conn.on('ReceiveMessage', function (m) {
      if (m.isFromAdmin) {
        render({ message: m.message, time: m.time, isMine: false });
        lastId = Math.max(lastId, m.id);
        if (!opened) { unread++; setBadge(); }
        else markRead();
        scroll();
      }
    });
    conn.start().catch(function () {});
  }
  function toggle(open) {
    opened = open === undefined ? panel.classList.contains('d-none') : open;
    panel.classList.toggle('d-none', !opened);
    if (opened) { unread = 0; setBadge(); scroll(); input.focus(); markRead(); }
  }
  fab.addEventListener('click', function () { toggle(); });
  document.getElementById('chatClose').addEventListener('click', function () { toggle(false); });
  function send() {
    var v = input.value.trim();
    if (!v) return;
    render({ message: v, time: 'vừa xong', isMine: true });
    scroll();
    input.value = '';
    if (conn && conn.state === signalR.HubConnectionState.Connected) {
      conn.invoke('SendMessage', '', v).catch(function () {});
    } else if (window.showToast) showToast('Mất kết nối chat, thử lại sau.', 'error');
  }
  document.getElementById('chatSend').addEventListener('click', send);
  input.addEventListener('keydown', function (e) { if (e.key === 'Enter') send(); });
  // Polling dự phòng
  setInterval(function () {
    if (!conn || conn.state !== signalR.HubConnectionState.Connected) {
      fetch('/Chat/History').then(function (r) { return r.json(); }).then(function (items) {
        items.filter(function (m) { return m.id > lastId; }).forEach(function (m) {
          render(m); lastId = m.id;
          if (m.isFromAdmin && !opened) { unread++; setBadge(); }
        });
        scroll();
      }).catch(function () {});
    }
  }, 6000);
})();
