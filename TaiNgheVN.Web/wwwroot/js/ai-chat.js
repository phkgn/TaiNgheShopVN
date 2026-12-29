// TaiNgheVN AI assistant widget (CSP-safe DOM rendering)
(function () {
  'use strict';

  var root = document.getElementById('aiChatRoot');
  if (!root) return;

  var fab = document.getElementById('aiChatFab');
  var panel = document.getElementById('aiChatPanel');
  var closeBtn = document.getElementById('aiChatClose');
  var messagesBox = document.getElementById('aiChatMessages');
  var suggestionsBox = document.getElementById('aiChatSuggestions');
  var form = document.getElementById('aiChatForm');
  var input = document.getElementById('aiChatInput');
  var sendBtn = document.getElementById('aiChatSend');
  var newBtn = document.getElementById('aiChatNew');
  var reindexBtn = document.getElementById('aiChatReindex');
  var statusEl = document.getElementById('aiChatStatus');
  var roleBadge = document.getElementById('aiChatRoleBadge');

  if (!fab || !panel) return;

  var isAuthenticated = root.getAttribute('data-authenticated') === 'true';
  var hydrated = false;
  var hydrating = false;
  var sending = false;
  var disabled = false;
  var newBusy = false;
  var reindexing = false;
  var lastSuggestions = [];
  var vndFormatter = null;

  try {
    if (window.Intl && typeof window.Intl.NumberFormat === 'function') {
      vndFormatter = new window.Intl.NumberFormat('vi-VN');
    }
  } catch (e) {
    vndFormatter = null;
  }

  function getCsrfToken() {
    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
    return tokenInput && typeof tokenInput.value === 'string' ? tokenInput.value : '';
  }

  function buildHeaders(includeJson) {
    var headers = {
      'RequestVerificationToken': getCsrfToken(),
      'X-Requested-With': 'XMLHttpRequest',
      'Accept': 'application/json'
    };
    if (includeJson) headers['Content-Type'] = 'application/json';
    return headers;
  }

  function setStatus(text) {
    if (statusEl) statusEl.textContent = text ? String(text) : '';
  }

  function asText(value) {
    if (value === null || value === undefined) return '';
    if (typeof value === 'string') return value;
    if (typeof value === 'number' || typeof value === 'boolean') return String(value);
    return '';
  }

  function createElement(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function isSafeUrl(url) {
    if (typeof url !== 'string' || url.length === 0) return false;
    if (/[\s\\]/.test(url)) return false;
    if (url.indexOf('//') === 0) return false;
    if (url.toLowerCase().indexOf('javascript:') !== -1) return false;
    return url.indexOf('/Products/') === 0 || url.indexOf('/Admin/') === 0;
  }

  function isSafeImageUrl(url) {
    if (typeof url !== 'string' || url.length === 0) return false;
    if (url.charAt(0) !== '/') return false;
    if (url.indexOf('//') === 0) return false;
    if (url.indexOf('\\') !== -1) return false;
    if (/\s/.test(url)) return false;
    return true;
  }

  function toFiniteNumber(value) {
    if (value === null || value === undefined || value === '') return null;
    var n = Number(value);
    return isFinite(n) ? n : null;
  }

  function formatVnd(value) {
    var n = toFiniteNumber(value);
    if (n === null) return '';
    var text;
    if (vndFormatter) text = vndFormatter.format(n);
    else text = n.toLocaleString('vi-VN');
    return text + ' ₫';
  }

  function formatPriceRange(card) {
    var from = toFiniteNumber(card.priceFrom);
    var to = toFiniteNumber(card.priceTo);
    if (from !== null && to !== null && from < to) {
      return formatVnd(from) + ' – ' + formatVnd(to);
    }
    if (from !== null) return formatVnd(from);
    if (to !== null) return formatVnd(to);
    return '';
  }

  function isAssistantRole(senderRole) {
    var role = asText(senderRole).toLowerCase();
    return role === 'assistant' || role === 'ai' || role === 'bot' || role === 'model';
  }

  function scrollToBottom() {
    if (!messagesBox) return;
    messagesBox.scrollTop = messagesBox.scrollHeight;
  }

  function clearNode(node) {
    if (!node) return;
    if (typeof node.replaceChildren === 'function') {
      node.replaceChildren();
      return;
    }
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function renderCitations(citations) {
    var list = createElement('ul', 'ai-chat-citations');
    var count = 0;
    citations.forEach(function (citation) {
      if (!citation || typeof citation !== 'object') return;
      var title = asText(citation.title) || asText(citation.source) || 'Nguồn tham khảo';
      var source = asText(citation.source);
      var item = createElement('li', 'ai-chat-citation');
      var url = citation.url;
      if (isSafeUrl(url)) {
        var link = createElement('a', 'ai-chat-citation__link', title);
        link.href = url;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        item.appendChild(link);
      } else {
        item.appendChild(createElement('span', 'ai-chat-citation__text', title));
      }
      if (source) item.appendChild(createElement('span', 'ai-chat-citation__source', source));
      list.appendChild(item);
      count++;
    });
    return count > 0 ? list : null;
  }

  function createProductIcon() {
    var icon = createElement('i', 'bi bi-headphones ai-chat-product__icon');
    icon.setAttribute('aria-hidden', 'true');
    return icon;
  }

  function renderProductCards(cards) {
    var container = createElement('div', 'ai-chat-products');
    var count = 0;
    cards.forEach(function (card) {
      if (!card || typeof card !== 'object') return;
      var item = createElement('article', 'ai-chat-product');
      var media = createElement('div', 'ai-chat-product__media');
      var nameText = asText(card.name) || 'Sản phẩm';

      if (isSafeImageUrl(card.imageUrl)) {
        var img = document.createElement('img');
        img.className = 'ai-chat-product__img';
        img.alt = nameText;
        img.loading = 'lazy';
        img.width = 56;
        img.height = 56;
        img.addEventListener('error', function () {
          if (img.parentNode) img.parentNode.removeChild(img);
          media.appendChild(createProductIcon());
        });
        img.src = card.imageUrl;
        media.appendChild(img);
      } else {
        media.appendChild(createProductIcon());
      }
      item.appendChild(media);

      var body = createElement('div', 'ai-chat-product__body');
      body.appendChild(createElement('div', 'ai-chat-product__name', nameText));

      var brand = asText(card.brand);
      if (brand) body.appendChild(createElement('div', 'ai-chat-product__brand', brand));

      var priceText = formatPriceRange(card);
      if (priceText) body.appendChild(createElement('div', 'ai-chat-product__price', priceText));

      var inStock = card.inStock === true || card.inStock === 'true';
      body.appendChild(createElement(
        'span',
        'ai-chat-product__stock ' + (inStock ? 'is-in-stock' : 'is-out-of-stock'),
        inStock ? 'Còn hàng' : 'Hết hàng'
      ));

      if (isSafeUrl(card.url)) {
        var productLink = createElement('a', 'ai-chat-product__link', 'Xem sản phẩm');
        productLink.href = card.url;
        productLink.target = '_blank';
        productLink.rel = 'noopener noreferrer';
        body.appendChild(productLink);
      }

      item.appendChild(body);
      container.appendChild(item);
      count++;
    });
    return count > 0 ? container : null;
  }

  function renderMessage(message) {
    if (!messagesBox || !message || typeof message !== 'object') return null;
    var assistant = isAssistantRole(message.senderRole);
    var wrap = createElement('div', 'ai-chat-msg ' + (assistant ? 'ai-chat-msg--assistant' : 'ai-chat-msg--user'));
    var content = asText(message.content);
    wrap.appendChild(createElement('div', 'ai-chat-msg__text', content));

    var citations = Array.isArray(message.citations) ? message.citations : [];
    if (citations.length > 0) {
      var citationNode = renderCitations(citations);
      if (citationNode) wrap.appendChild(citationNode);
    }

    var productCards = Array.isArray(message.productCards) ? message.productCards : [];
    if (productCards.length > 0) {
      var cardNode = renderProductCards(productCards);
      if (cardNode) wrap.appendChild(cardNode);
    }

    messagesBox.appendChild(wrap);
    return wrap;
  }

  function welcomeText() {
    var role = asText(root.getAttribute('data-role'));
    if (role === 'Admin') {
      return 'Xin chào quản trị viên! Tôi có thể hỗ trợ tra cứu doanh thu, đơn hàng, tồn kho, nhật ký và trạng thái hệ thống AI.';
    }
    if (role === 'Manager') {
      return 'Xin chào quản lý! Tôi có thể hỗ trợ tra cứu đơn hàng, đổi trả, hàng sắp hết kho và đánh giá chờ duyệt.';
    }
    return 'Xin chào! Tôi là trợ lý AI TaiNgheVN. Hỏi tôi về sản phẩm, so sánh tai nghe, chính sách đổi trả, đơn hàng hoặc ưu đãi của bạn.';
  }

  function renderWelcome() {
    if (!messagesBox) return;
    var wrap = createElement('div', 'ai-chat-msg ai-chat-msg--assistant');
    wrap.appendChild(createElement('div', 'ai-chat-msg__text', welcomeText()));
    messagesBox.appendChild(wrap);
  }

  function renderSuggestions(suggestions) {
    if (!suggestionsBox) return;
    clearNode(suggestionsBox);
    var count = 0;
    (Array.isArray(suggestions) ? suggestions : []).forEach(function (suggestion) {
      if (typeof suggestion !== 'string') return;
      var text = suggestion.trim();
      if (!text) return;
      var button = createElement('button', 'ai-chat-suggestion', text);
      button.type = 'button';
      button.addEventListener('click', function () {
        if (disabled || sending) return;
        if (input) input.value = text;
        sendMessage(text);
      });
      suggestionsBox.appendChild(button);
      count++;
    });
    suggestionsBox.hidden = count === 0;
  }

  function updateControls() {
    var locked = sending || disabled;
    if (input) input.disabled = locked;
    if (sendBtn) sendBtn.disabled = locked;
    if (newBtn) newBtn.disabled = locked || newBusy;
    if (reindexBtn) reindexBtn.disabled = locked || reindexing;
    if (suggestionsBox) {
      var buttons = suggestionsBox.querySelectorAll('button.ai-chat-suggestion');
      for (var i = 0; i < buttons.length; i++) {
        buttons[i].disabled = locked || !isAuthenticated;
      }
    }
  }

  function disableForm() {
    disabled = true;
    root.classList.add('ai-chat-disabled');
    if (form) form.classList.add('is-disabled');
    updateControls();
  }

  function applySession(data) {
    if (!data || typeof data !== 'object') return;
    var roleLabel = asText(data.roleLabel);
    if (roleLabel) {
      if (roleBadge) roleBadge.textContent = roleLabel;
      root.setAttribute('data-role-label', roleLabel);
    }
    var role = asText(data.role);
    if (role) root.setAttribute('data-role', role);

    var messages = Array.isArray(data.messages) ? data.messages : [];
    clearNode(messagesBox);
    if (messagesBox) {
      if (messages.length > 0) {
        messages.forEach(function (message) { renderMessage(message); });
      } else {
        renderWelcome();
      }
    }

    lastSuggestions = Array.isArray(data.suggestions) ? data.suggestions.slice() : [];
    renderSuggestions(lastSuggestions);
    setStatus('');
    scrollToBottom();
  }

  function hydrate() {
    if (!isAuthenticated || hydrating || hydrated) return;
    hydrating = true;
    setStatus('Đang tải cuộc trò chuyện...');

    fetch('/api/ai-chat/session', {
      method: 'GET',
      headers: buildHeaders(false),
      credentials: 'same-origin',
      cache: 'no-store'
    }).then(function (res) {
      if (res.status === 401) {
        setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
        disableForm();
        hydrated = true;
        return null;
      }
      if (res.status === 403) {
        setStatus('Tài khoản của bạn không đủ quyền sử dụng trợ lý AI.');
        disableForm();
        hydrated = true;
        return null;
      }
      if (!res.ok) throw new Error('HTTP ' + res.status);
      return res.json();
    }).then(function (data) {
      if (data === null) return;
      if (data && data.isAuthenticated === false) {
        isAuthenticated = false;
        root.setAttribute('data-authenticated', 'false');
        setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
        disableForm();
        hydrated = true;
        return;
      }
      applySession(data);
      hydrated = true;
    }).catch(function () {
      setStatus('Không tải được cuộc trò chuyện. Vui lòng thử lại.');
    }).then(function () {
      hydrating = false;
    });
  }

  function readErrorMessage(body) {
    if (!body) return '';
    if (typeof body === 'string') return body.trim().slice(0, 300);
    if (typeof body !== 'object') return '';
    var raw = body.message || body.title || body.error;
    if (raw && typeof raw === 'object') raw = raw.message;
    return asText(raw).trim().slice(0, 300);
  }

  function handleAssistantResponse(data) {
    if (!data || typeof data !== 'object') {
      setStatus('Trợ lý AI không trả về nội dung hợp lệ.');
      return;
    }
    var rawMessage = data.message;
    if (rawMessage !== null && rawMessage !== undefined && typeof rawMessage !== 'string') {
      rawMessage = '';
    }
    var content = typeof rawMessage === 'string' && rawMessage ? rawMessage : asText(data.answer);
    var citations = Array.isArray(data.citations) ? data.citations : [];
    var productCards = Array.isArray(data.productCards) ? data.productCards : [];

    if (!content && citations.length === 0 && productCards.length === 0) {
      setStatus('Trợ lý AI không trả về nội dung hợp lệ.');
      return;
    }

    renderMessage({
      senderRole: 'Assistant',
      content: content,
      citations: citations,
      productCards: productCards
    });
    setStatus('');
  }

  function sendMessage(text) {
    if (disabled || sending) return;
    var content = typeof text === 'string' ? text.trim() : '';
    if (!content) return;
    if (content.length > 2000) {
      setStatus('Câu hỏi quá dài (tối đa 2000 ký tự).');
      return;
    }

    sending = true;
    if (input) input.value = '';
    updateControls();
    setStatus('Đang trả lời...');

    renderMessage({ senderRole: 'User', content: content, citations: [], productCards: [] });
    scrollToBottom();

    fetch('/api/ai-chat/messages', {
      method: 'POST',
      headers: buildHeaders(true),
      credentials: 'same-origin',
      body: JSON.stringify({ message: content })
    }).then(function (res) {
      if (res.status === 401) {
        setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
        disableForm();
        return null;
      }
      if (res.status === 403) {
        setStatus('Tài khoản của bạn không đủ quyền sử dụng chức năng này.');
        disableForm();
        return null;
      }
      if (res.status === 429) {
        setStatus('Bạn thao tác quá nhanh. Vui lòng đợi giây lát rồi thử lại.');
        return null;
      }
      if (res.status === 400) {
        return res.json().then(function (body) {
          var message = readErrorMessage(body);
          setStatus(message || 'Yêu cầu không hợp lệ.');
        }).catch(function () {
          setStatus('Yêu cầu không hợp lệ.');
        });
      }
      if (!res.ok) {
        setStatus('Không gửi được câu hỏi. Vui lòng thử lại sau.');
        return null;
      }
      return res.json().then(function (data) {
        handleAssistantResponse(data);
      });
    }).catch(function () {
      setStatus('Không kết nối được tới trợ lý AI. Vui lòng kiểm tra mạng và thử lại.');
    }).then(function () {
      sending = false;
      updateControls();
      scrollToBottom();
    });
  }

  function submitCurrentInput() {
    if (!input || disabled || sending) return;
    var text = input.value ? input.value.trim() : '';
    if (!text) return;
    sendMessage(text);
  }

  function startNewConversation() {
    if (!newBtn || disabled || sending || newBusy) return;
    newBusy = true;
    updateControls();
    setStatus('Đang tạo cuộc trò chuyện mới...');

    fetch('/api/ai-chat/messages', {
      method: 'DELETE',
      headers: buildHeaders(false),
      credentials: 'same-origin'
    }).then(function (res) {
      if (res.status === 401) {
        setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
        disableForm();
        return;
      }
      if (res.status === 403) {
        setStatus('Tài khoản của bạn không đủ quyền thực hiện chức năng này.');
        return;
      }
      if (!res.ok) {
        setStatus('Không thể tạo cuộc trò chuyện mới. Vui lòng thử lại.');
        return;
      }
      clearNode(messagesBox);
      renderWelcome();
      renderSuggestions(lastSuggestions);
      setStatus('Đã bắt đầu cuộc trò chuyện mới.');
      scrollToBottom();
    }).catch(function () {
      setStatus('Không thể tạo cuộc trò chuyện mới. Vui lòng kiểm tra kết nối.');
    }).then(function () {
      newBusy = false;
      updateControls();
    });
  }

  function triggerReindex() {
    if (!reindexBtn || disabled || sending || reindexing) return;
    reindexing = true;
    updateControls();
    setStatus('Đang xếp hàng đồng bộ...');

    fetch('/api/ai-chat/admin/reindex', {
      method: 'POST',
      headers: buildHeaders(false),
      credentials: 'same-origin'
    }).then(function (res) {
      if (res.status === 401) {
        setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
        disableForm();
        return;
      }
      if (res.status === 403) {
        setStatus('Tài khoản của bạn không đủ quyền thực hiện đồng bộ.');
        return;
      }
      if (res.status === 429) {
        setStatus('Đồng bộ đang trong thời gian chờ. Vui lòng thử lại sau ít phút.');
        return;
      }
      if (!res.ok) {
        setStatus('Không thể bắt đầu đồng bộ dữ liệu AI. Vui lòng thử lại.');
        return;
      }
      return res.json().then(function (data) {
        var jobCount = data && toFiniteNumber(data.jobCount);
        if (jobCount === null) jobCount = 0;
        setStatus('Đã xếp hàng đồng bộ ' + jobCount + ' tác vụ.');
      }).catch(function () {
        setStatus('Đã xếp hàng đồng bộ.');
      });
    }).catch(function () {
      setStatus('Không thể bắt đầu đồng bộ dữ liệu AI. Vui lòng kiểm tra kết nối.');
    }).then(function () {
      reindexing = false;
      updateControls();
    });
  }

  function isPanelOpen() {
    return panel.hidden === false;
  }

  function openPanel() {
    panel.hidden = false;
    fab.setAttribute('aria-expanded', 'true');
    fab.classList.add('is-open');
    if (isAuthenticated && !hydrated) hydrate();
    if (input && !input.disabled) {
      try { input.focus(); } catch (e) { }
    }
    scrollToBottom();
  }

  function closePanel() {
    panel.hidden = true;
    fab.setAttribute('aria-expanded', 'false');
    fab.classList.remove('is-open');
  }

  fab.addEventListener('click', function () {
    if (isPanelOpen()) closePanel();
    else openPanel();
  });

  if (closeBtn) closeBtn.addEventListener('click', closePanel);

  document.addEventListener('keydown', function (event) {
    if (event.key === 'Escape' && isPanelOpen()) closePanel();
  });

  if (form) {
    form.addEventListener('submit', function (event) {
      event.preventDefault();
      submitCurrentInput();
    });
  }

  if (input) {
    input.addEventListener('keydown', function (event) {
      if (event.key !== 'Enter' || event.shiftKey || event.isComposing) return;
      event.preventDefault();
      submitCurrentInput();
    });
  }

  if (newBtn) newBtn.addEventListener('click', startNewConversation);
  if (reindexBtn) reindexBtn.addEventListener('click', triggerReindex);

  updateControls();
})();
