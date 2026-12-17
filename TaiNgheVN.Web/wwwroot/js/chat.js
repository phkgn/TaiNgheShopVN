// TaiNgheVN customer chat widget (SignalR + polling fallback)
(function () {
  var fab = document.getElementById('chatFab');
  if (!fab) return;
  var panel = document.getElementById('chatPanel');
  var box = document.getElementById('chatMessages');
  var input = document.getElementById('chatInput');
  var badge = document.getElementById('chatFabBadge');
  var lastId = 0, opened = false, unread = 0, pendingRead = false, conn = null;

  function esc(s) { return String(s ?? '').replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function scroll() { box.scrollTop = box.scrollHeight; }
  function render(m) {
    var mine = !!m.isMine;
    var wrap = document.createElement('div');
    wrap.className = 'chat-msg' + (mine ? ' mine' : '');
    var text = document.createElement('div');
    text.textContent = m.message;
    var meta = document.createElement('div');
    meta.className = 'chat-msg__meta';
    meta.textContent = m.time || '';
    wrap.appendChild(text);
    wrap.appendChild(meta);
    box.appendChild(wrap);
  }
  function setBadge() {
    if (!badge) return;
    if (unread > 0) { badge.textContent = unread > 9 ? '9+' : unread; badge.classList.remove('d-none'); }
    else badge.classList.add('d-none');
  }
  function isConnected() {
    return !!(conn && typeof signalR !== 'undefined' && signalR.HubConnectionState &&
      conn.state === signalR.HubConnectionState.Connected);
  }
  function markRead() {
    if (!isConnected()) {
      // SignalR chưa nối xong: đánh dấu chờ, sẽ gọi lại khi kết nối/reconnect thành công.
      pendingRead = true;
      return;
    }
    pendingRead = false;
    conn.invoke('MarkRead', '').catch(function () { if (opened) pendingRead = true; });
  }

  function fetchHistory() {
    return fetch('/Chat/History', { headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' } })
      .then(function (r) { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); });
  }
  function historyMessages(data) {
    if (Array.isArray(data)) return data;
    return (data && Array.isArray(data.messages)) ? data.messages : [];
  }
  function historyUnread(data, items) {
    if (data && typeof data.unreadCount === 'number' && isFinite(data.unreadCount)) {
      return Math.max(0, Math.floor(data.unreadCount));
    }
    return items.filter(function (m) { return m.isFromAdmin && !m.isRead; }).length;
  }

  fetchHistory().then(function (data) {
    var items = historyMessages(data);
    items.forEach(function (m) { render(m); lastId = Math.max(lastId, m.id); });
    if (!opened) {
      unread = historyUnread(data, items);
      setBadge();
    } else {
      markRead();
    }
    scroll();
    startConn();
  }).catch(function () { startConn(); });

  function startConn() {
    // CDN SignalR lỗi/không tải được → vẫn chạy polling fallback phía dưới
    if (typeof signalR === 'undefined') return;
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
    function flushRead() { if (opened || pendingRead) markRead(); }
    conn.start().then(flushRead).catch(function () {});
    if (conn.onreconnected) conn.onreconnected(flushRead);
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
    var connected = conn && typeof signalR !== 'undefined' && conn.state === signalR.HubConnectionState.Connected;
    if (connected) {
      conn.invoke('SendMessage', '', v).catch(function () {});
    } else if (window.showToast) showToast('Mất kết nối chat, thử lại sau.', 'error');
  }
  document.getElementById('chatSend').addEventListener('click', send);
  input.addEventListener('keydown', function (e) { if (e.key === 'Enter') send(); });
  // Polling dự phòng
  setInterval(function () {
    var connectedState = (typeof signalR !== 'undefined' && signalR.HubConnectionState) ? signalR.HubConnectionState.Connected : 1;
    if (!conn || conn.state !== connectedState) {
      fetchHistory().then(function (data) {
        historyMessages(data).filter(function (m) { return m.id > lastId; }).forEach(function (m) {
          render(m); lastId = Math.max(lastId, m.id);
          if (m.isFromAdmin && !opened) { unread++; setBadge(); }
          else if (m.isFromAdmin && opened) { markRead(); }
        });
        scroll();
      }).catch(function () {});
    }
  }, 6000);
})();
