// TaiNgheVN customer chat widget (SignalR + polling fallback)
(function () {
  var fab = document.getElementById('chatFab');
  if (!fab) return;
  var panel = document.getElementById('chatPanel');
  var box = document.getElementById('chatMessages');
  var input = document.getElementById('chatInput');
  var badge = document.getElementById('chatFabBadge');
  var sendBtn = document.getElementById('chatSend');
  var loadMoreBtn = document.getElementById('chatLoadMore');
  var lastId = 0, oldestId = null, hasMore = false, loadingOlder = false;
  var opened = false, unread = 0, pendingRead = false, sending = false, conn = null;
  var closingTimer = null, fabTapTimer = null;
  var reduceMotion = !!(window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches);

  function esc(s) { return String(s ?? '').replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function scroll() { box.scrollTop = box.scrollHeight; }
  function render(m, beforeNode) {
    var mine = !!m.isMine;
    var wrap = document.createElement('div');
    wrap.className = 'chat-msg' + (mine ? ' mine' : '') + (m.pending ? ' chat-msg--pending' : '');
    var text = document.createElement('div');
    text.textContent = m.message;
    var meta = document.createElement('div');
    meta.className = 'chat-msg__meta';
    meta.textContent = m.time || '';
    wrap.appendChild(text);
    wrap.appendChild(meta);
    if (beforeNode) box.insertBefore(wrap, beforeNode);
    else box.appendChild(wrap);
    return wrap;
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

  function fetchHistory(beforeId, limit) {
    var url = '/Chat/History';
    var params = [];
    if (beforeId) params.push('beforeId=' + encodeURIComponent(beforeId));
    if (limit) params.push('limit=' + encodeURIComponent(limit));
    if (params.length) url += '?' + params.join('&');
    return fetch(url, { headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' } })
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
  function historyOldestId(data, items) {
    if (data && typeof data.oldestId === 'number') return data.oldestId;
    return items.length ? items[0].id : null;
  }
  function updateLoadMore() {
    if (!loadMoreBtn) return;
    loadMoreBtn.classList.toggle('d-none', !(hasMore && oldestId !== null && oldestId !== undefined));
  }
  function loadOlderMessages() {
    if (loadingOlder || !hasMore || oldestId === null || oldestId === undefined) return;
    loadingOlder = true;
    if (loadMoreBtn) loadMoreBtn.disabled = true;
    fetchHistory(oldestId, 50).then(function (data) {
      var items = historyMessages(data);
      var anchor = box.querySelector('.chat-msg');
      var prevHeight = box.scrollHeight;
      var prevTop = box.scrollTop;
      // Items trả về đã tăng dần theo Id; chèn lần lượt trước anchor cố định để giữ đúng thứ tự.
      items.forEach(function (m) { render(m, anchor); });
      if (items.length) oldestId = historyOldestId(data, items);
      hasMore = !!(data && data.hasMore);
      box.scrollTop = prevTop + (box.scrollHeight - prevHeight);
    }).catch(function () {
      if (window.showToast) showToast('Không tải được tin cũ hơn, thử lại.', 'error');
    }).then(function () {
      loadingOlder = false;
      if (loadMoreBtn) loadMoreBtn.disabled = false;
      updateLoadMore();
    });
  }
  if (loadMoreBtn) loadMoreBtn.addEventListener('click', loadOlderMessages);

  fetchHistory().then(function (data) {
    var items = historyMessages(data);
    items.forEach(function (m) { render(m); lastId = Math.max(lastId, m.id); });
    if (items.length) oldestId = historyOldestId(data, items);
    hasMore = !!(data && data.hasMore);
    updateLoadMore();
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
    var opening = open === undefined
      ? (panel.classList.contains('d-none') || panel.classList.contains('is-closing'))
      : open;
    opened = opening;
    if (closingTimer) { clearTimeout(closingTimer); closingTimer = null; }
    if (opened) {
      panel.classList.remove('d-none', 'is-closing', 'is-open');
      void panel.offsetWidth;
      panel.classList.add('is-open');
      fab.classList.add('is-active');
      fab.setAttribute('aria-expanded', 'true');
      unread = 0; setBadge(); scroll(); input.focus(); markRead();
    } else {
      panel.classList.remove('is-open');
      fab.classList.remove('is-active');
      fab.setAttribute('aria-expanded', 'false');
      if (reduceMotion) {
        panel.classList.add('d-none');
      } else {
        panel.classList.add('is-closing');
        closingTimer = window.setTimeout(function () {
          panel.classList.add('d-none');
          panel.classList.remove('is-closing');
          closingTimer = null;
        }, 190);
      }
    }
  }
  fab.addEventListener('click', function () {
    if (!reduceMotion) {
      fab.classList.remove('is-tapped');
      void fab.offsetWidth;
      fab.classList.add('is-tapped');
      if (fabTapTimer) clearTimeout(fabTapTimer);
      fabTapTimer = window.setTimeout(function () {
        fab.classList.remove('is-tapped');
        fabTapTimer = null;
      }, 470);
    }
    toggle();
  });
  document.getElementById('chatClose').addEventListener('click', function () { toggle(false); });
  function send() {
    if (sending) return;
    var v = input.value.trim();
    if (!v) return;
    if (v.length > 2000) {
      if (window.showToast) showToast('Tin nhắn quá dài (tối đa 2000 ký tự).', 'error');
      return;
    }
    if (!isConnected()) {
      // Chưa kết nối: không render tin giả đã gửi và giữ nguyên nội dung để thử lại.
      if (window.showToast) showToast('Mất kết nối chat, thử lại sau.', 'error');
      return;
    }
    sending = true;
    if (sendBtn) sendBtn.disabled = true;
    // Trạng thái optimistic là "đang gửi"; chỉ chuyển sang đã gửi khi hub xác nhận đã lưu.
    var wrap = render({ message: v, time: 'Đang gửi…', isMine: true, pending: true });
    scroll();
    input.value = '';
    function finish() {
      sending = false;
      if (sendBtn) sendBtn.disabled = false;
    }
    function fail() {
      if (wrap.parentNode) wrap.parentNode.removeChild(wrap);
      if (!input.value.trim()) input.value = v;
      finish();
      if (window.showToast) showToast('Không gửi được tin nhắn, thử lại.', 'error');
    }
    conn.invoke('SendMessage', '', v).then(function (res) {
      if (!res || res.id === undefined || res.id === null) { fail(); return; }
      wrap.classList.remove('chat-msg--pending');
      var meta = wrap.querySelector('.chat-msg__meta');
      if (meta) meta.textContent = res.time || 'vừa xong';
      lastId = Math.max(lastId, res.id);
      finish();
    }, fail);
  }
  document.getElementById('chatSend').addEventListener('click', send);
  input.addEventListener('keydown', function (e) { if (e.key === 'Enter') send(); });
  // Polling dự phòng
  setInterval(function () {
    var connectedState = (typeof signalR !== 'undefined' && signalR.HubConnectionState) ? signalR.HubConnectionState.Connected : 1;
    if (!conn || conn.state !== connectedState) {
      fetchHistory().then(function (data) {
        var items = historyMessages(data);
        items.filter(function (m) { return m.id > lastId; }).forEach(function (m) {
          render(m); lastId = Math.max(lastId, m.id);
          if (m.isFromAdmin && !opened) { unread++; setBadge(); }
          else if (m.isFromAdmin && opened) { markRead(); }
        });
        if (oldestId === null && items.length) {
          oldestId = historyOldestId(data, items);
          hasMore = !!(data && data.hasMore);
          updateLoadMore();
        }
        scroll();
      }).catch(function () {});
    }
  }, 6000);
})();
