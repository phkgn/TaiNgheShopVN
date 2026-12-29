// TaiNgheVN AI assistant widget (CSP-safe DOM rendering)
(function () {
  'use strict';

  var root = document.getElementById('aiChatRoot');
  if (!root) return;

  var fab = document.getElementById('aiChatFab');
  var panel = document.getElementById('aiChatPanel');
  var expandBtn = document.getElementById('aiChatExpand');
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
    return url === '/Cart'
      || url.indexOf('/Cart?') === 0
      || url.indexOf('/Products') === 0
      || url.indexOf('/Home/') === 0
      || url.indexOf('/Account/') === 0
      || url.indexOf('/Orders/') === 0
      || url.indexOf('/Returns/') === 0
      || url.indexOf('/Admin/') === 0;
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

  var MAX_VISIBLE_PRODUCT_CARDS = 6;

  function renderProductCardItem(card) {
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
    return item;
  }

  function renderProductCards(cards) {
    var validCards = [];
    cards.forEach(function (card) {
      if (card && typeof card === 'object') validCards.push(card);
    });
    if (validCards.length === 0) return null;

    var container = createElement('div', 'ai-chat-products');
    var visibleCount = Math.min(validCards.length, MAX_VISIBLE_PRODUCT_CARDS);
    for (var i = 0; i < visibleCount; i++) {
      container.appendChild(renderProductCardItem(validCards[i]));
    }

    if (validCards.length > MAX_VISIBLE_PRODUCT_CARDS) {
      var extraCount = validCards.length - MAX_VISIBLE_PRODUCT_CARDS;
      var extraWrap = createElement('div', 'ai-chat-products');
      extraWrap.hidden = true;
      for (var j = MAX_VISIBLE_PRODUCT_CARDS; j < validCards.length; j++) {
        extraWrap.appendChild(renderProductCardItem(validCards[j]));
      }
      var toggleBtn = createElement('button', 'ai-chat-products__more', 'Xem thêm ' + extraCount + ' sản phẩm');
      toggleBtn.type = 'button';
      toggleBtn.addEventListener('click', function () {
        var expanded = !extraWrap.hidden;
        extraWrap.hidden = expanded;
        toggleBtn.textContent = expanded ? ('Xem thêm ' + extraCount + ' sản phẩm') : 'Thu gọn danh sách';
      });
      container.appendChild(extraWrap);
      container.appendChild(toggleBtn);
    }

    return container;
  }

  // ---- CSP-safe DOM-only Markdown & Table Renderer (zero innerHTML) ----
  function appendInlineFormatted(parent, text) {
    if (!text) return;
    // Match markdown link [label](url), **bold**, `code`, *italic*, or bare internal path /Products/... /Admin/...
    var tokenRegex = /(\[([^\]]+)\]\(([^)\s]+)\)|\*\*([^*]+)\*\*|`([^`]+)`|\*([^*]+)\*|(\/(?:Products|Admin)\/[A-Za-z0-9_\-\/]+))/g;
    var lastIndex = 0;
    var match;
    while ((match = tokenRegex.exec(text)) !== null) {
      if (match.index > lastIndex) {
        parent.appendChild(document.createTextNode(text.slice(lastIndex, match.index)));
      }
      if (match[2] !== undefined && match[3] !== undefined) {
        var linkLabel = match[2];
        var linkUrl = match[3];
        if (isSafeUrl(linkUrl)) {
          var a = createElement('a', 'ai-chat-inline-link', linkLabel);
          a.href = linkUrl;
          a.target = '_blank';
          a.rel = 'noopener noreferrer';
          parent.appendChild(a);
        } else {
          parent.appendChild(document.createTextNode(linkLabel));
        }
      } else if (match[4] !== undefined) {
        parent.appendChild(createElement('strong', '', match[4]));
      } else if (match[5] !== undefined) {
        parent.appendChild(createElement('code', 'ai-chat-md-code', match[5]));
      } else if (match[6] !== undefined) {
        parent.appendChild(createElement('em', '', match[6]));
      } else if (match[7] !== undefined) {
        var bareUrl = match[7];
        if (isSafeUrl(bareUrl)) {
          var bareLink = createElement('a', 'ai-chat-inline-link', bareUrl);
          bareLink.href = bareUrl;
          bareLink.target = '_blank';
          bareLink.rel = 'noopener noreferrer';
          parent.appendChild(bareLink);
        } else {
          parent.appendChild(document.createTextNode(bareUrl));
        }
      }
      lastIndex = tokenRegex.lastIndex;
    }
    if (lastIndex < text.length) {
      parent.appendChild(document.createTextNode(text.slice(lastIndex)));
    }
  }

  function splitTableRow(line) {
    var trimmed = line.trim();
    if (trimmed.charAt(0) === '|') trimmed = trimmed.slice(1);
    if (trimmed.length > 0 && trimmed.charAt(trimmed.length - 1) === '|') trimmed = trimmed.slice(0, -1);
    return trimmed.split('|').map(function (cell) { return cell.trim(); });
  }

  function isTableSeparatorLine(line, expectedCols) {
    var trimmed = line.trim();
    if (trimmed.indexOf('|') === -1) return false;
    var cells = splitTableRow(trimmed);
    if (cells.length === 0) return false;
    if (expectedCols !== undefined && cells.length !== expectedCols) return false;
    for (var i = 0; i < cells.length; i++) {
      if (!/^:?-{2,}:?$/.test(cells[i])) return false;
    }
    return true;
  }

  function isTableRowLine(line) {
    var trimmed = line.trim();
    return trimmed.indexOf('|') !== -1 && splitTableRow(trimmed).length >= 1;
  }

  function renderRichMarkdown(container, markdown) {
    clearNode(container);
    container.className = 'ai-chat-msg__text ai-chat-md';
    var raw = asText(markdown).replace(/\r\n/g, '\n');
    if (!raw) return;

    var lines = raw.split('\n');
    var i = 0;
    while (i < lines.length) {
      var line = lines[i];
      var trimmed = line.trim();

      if (!trimmed) {
        i++;
        continue;
      }

      // Markdown table: header row + matching separator row + 0..N body rows
      if (i + 1 < lines.length && isTableRowLine(line)) {
        var headers = splitTableRow(line);
        if (headers.length >= 1 && isTableSeparatorLine(lines[i + 1], headers.length)) {
          var tableWrap = createElement('div', 'ai-chat-table-wrap');
          var table = createElement('table', 'ai-chat-table');
          var thead = document.createElement('thead');
          var headTr = document.createElement('tr');
          for (var h = 0; h < headers.length; h++) {
            var th = document.createElement('th');
            appendInlineFormatted(th, headers[h]);
            headTr.appendChild(th);
          }
          thead.appendChild(headTr);
          table.appendChild(thead);

          var tbody = document.createElement('tbody');
          i += 2;
          while (i < lines.length && lines[i].trim() && isTableRowLine(lines[i])) {
            var rowCells = splitTableRow(lines[i]);
            var tr = document.createElement('tr');
            for (var c = 0; c < headers.length; c++) {
              var td = document.createElement('td');
              appendInlineFormatted(td, c < rowCells.length ? rowCells[c] : '');
              tr.appendChild(td);
            }
            tbody.appendChild(tr);
            i++;
          }
          table.appendChild(tbody);
          tableWrap.appendChild(table);
          container.appendChild(tableWrap);
          continue;
        }
      }

      // Heading (#, ##, ###)
      var headingMatch = /^#{1,4}\s+(.+)$/.exec(trimmed);
      if (headingMatch) {
        var hDiv = createElement('div', 'ai-chat-md-h');
        appendInlineFormatted(hDiv, headingMatch[1]);
        container.appendChild(hDiv);
        i++;
        continue;
      }

      // Unordered list (- or *)
      if (/^[-*•]\s+/.test(trimmed)) {
        var ul = createElement('ul', 'ai-chat-md-list');
        while (i < lines.length && /^[-*•]\s+/.test(lines[i].trim())) {
          var li = document.createElement('li');
          appendInlineFormatted(li, lines[i].trim().replace(/^[-*•]\s+/, ''));
          ul.appendChild(li);
          i++;
        }
        container.appendChild(ul);
        continue;
      }

      // Ordered list (1. )
      if (/^\d+\.\s+/.test(trimmed)) {
        var ol = createElement('ol', 'ai-chat-md-list');
        while (i < lines.length && /^\d+\.\s+/.test(lines[i].trim())) {
          var oli = document.createElement('li');
          appendInlineFormatted(oli, lines[i].trim().replace(/^\d+\.\s+/, ''));
          ol.appendChild(oli);
          i++;
        }
        container.appendChild(ol);
        continue;
      }

      // Regular paragraph
      var p = createElement('p', 'ai-chat-md-p');
      appendInlineFormatted(p, trimmed);
      container.appendChild(p);
      i++;
    }
  }

  function createTypingIndicator(labelText) {
    var wrap = createElement('div', 'ai-chat-typing');
    var dots = createElement('span', 'ai-chat-typing__dots');
    dots.setAttribute('aria-hidden', 'true');
    dots.appendChild(createElement('span', 'ai-chat-typing__dot'));
    dots.appendChild(createElement('span', 'ai-chat-typing__dot'));
    dots.appendChild(createElement('span', 'ai-chat-typing__dot'));
    wrap.appendChild(dots);
    var label = createElement('span', 'ai-chat-typing__label', labelText || 'Đang suy nghĩ...');
    wrap.appendChild(label);
    return { wrap: wrap, label: label };
  }

  function renderMessage(message) {
    if (!messagesBox || !message || typeof message !== 'object') return null;
    var assistant = isAssistantRole(message.senderRole);
    var wrap = createElement('div', 'ai-chat-msg ' + (assistant ? 'ai-chat-msg--assistant' : 'ai-chat-msg--user'));
    var content = asText(message.content);
    var textEl = createElement('div', 'ai-chat-msg__text');
    if (assistant) {
      renderRichMarkdown(textEl, content);
    } else {
      textEl.textContent = content;
    }
    wrap.appendChild(textEl);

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
    if (newBtn) {
      newBtn.disabled = disabled || newBusy;
      newBtn.textContent = sending ? 'Dừng trả lời' : 'Cuộc trò chuyện mới';
    }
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

  function sendMessageFallbackJson(content, assistantWrap, textEl) {
    return fetch('/api/ai-chat/messages', {
      method: 'POST',
      headers: buildHeaders(true),
      credentials: 'same-origin',
      body: JSON.stringify({ message: content })
    }).then(function (res) {
      if (res.status === 401) {
        if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
        setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
        disableForm();
        return null;
      }
      if (res.status === 403) {
        if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
        setStatus('Tài khoản của bạn không đủ quyền sử dụng chức năng này.');
        disableForm();
        return null;
      }
      if (res.status === 429) {
        if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
        setStatus('Bạn thao tác quá nhanh. Vui lòng đợi giây lát rồi thử lại.');
        return null;
      }
      if (res.status === 400) {
        if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
        return res.json().then(function (body) {
          setStatus(readErrorMessage(body) || 'Yêu cầu không hợp lệ.');
        }).catch(function () {
          setStatus('Yêu cầu không hợp lệ.');
        });
      }
      if (!res.ok) {
        if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
        setStatus('Không gửi được câu hỏi. Vui lòng thử lại sau.');
        return null;
      }
      return res.json().then(function (data) {
        if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
        handleAssistantResponse(data);
      });
    });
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
    setStatus('Đang phản hồi...');

    renderMessage({ senderRole: 'User', content: content, citations: [], productCards: [] });

    // Show assistant bubble with 3-dot typing indicator immediately
    var assistantWrap = createElement('div', 'ai-chat-msg ai-chat-msg--assistant');
    var textEl = createElement('div', 'ai-chat-msg__text');
    var typing = createTypingIndicator('Đang tra cứu dữ liệu...');
    textEl.appendChild(typing.wrap);
    assistantWrap.appendChild(textEl);
    if (messagesBox) messagesBox.appendChild(assistantWrap);
    scrollToBottom();

    var streamHeaders = buildHeaders(true);
    streamHeaders['Accept'] = 'text/event-stream';

    var supportsStream = typeof window.ReadableStream !== 'undefined' && typeof window.TextDecoder !== 'undefined';
    var requestPromise;

    if (!supportsStream) {
      requestPromise = sendMessageFallbackJson(content, assistantWrap, textEl);
    } else {
      var activeAbortController = typeof window.AbortController === 'function' ? new window.AbortController() : null;
      if (newBtn) {
        newBtn._abortActiveStream = function () {
          if (activeAbortController) {
            try { activeAbortController.abort(); } catch (e) { }
          }
        };
      }

      requestPromise = fetch('/api/ai-chat/messages/stream', {
        method: 'POST',
        headers: streamHeaders,
        credentials: 'same-origin',
        signal: activeAbortController ? activeAbortController.signal : undefined,
        body: JSON.stringify({ message: content })
      }).then(function (res) {
        if (res.status === 404 || res.status === 405) {
          return sendMessageFallbackJson(content, assistantWrap, textEl);
        }
        if (res.status === 401) {
          if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
          setStatus('Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.');
          disableForm();
          return null;
        }
        if (res.status === 403) {
          if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
          setStatus('Tài khoản của bạn không đủ quyền sử dụng chức năng này.');
          disableForm();
          return null;
        }
        if (res.status === 429) {
          if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
          setStatus('Bạn thao tác quá nhanh. Vui lòng đợi giây lát rồi thử lại.');
          return null;
        }
        if (res.status === 400) {
          if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
          return res.json().then(function (body) {
            setStatus(readErrorMessage(body) || 'Yêu cầu không hợp lệ.');
          }).catch(function () {
            setStatus('Yêu cầu không hợp lệ.');
          });
        }
        if (!res.ok) {
          if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
          setStatus('Hệ thống AI đang bận hoặc gặp sự cố tạm thời. Vui lòng thử lại sau.');
          return null;
        }
        if (!res.body) {
          return sendMessageFallbackJson(content, assistantWrap, textEl);
        }

        var reader = res.body.getReader();
        var decoder = new window.TextDecoder('utf-8');
        var sseBuffer = '';
        var accumulated = '';
        var rafScheduled = false;
        var finished = false;

        function scheduleRender() {
          if (rafScheduled) return;
          rafScheduled = true;
          var renderFn = function () {
            rafScheduled = false;
            renderRichMarkdown(textEl, accumulated);
            scrollToBottom();
          };
          if (typeof window.requestAnimationFrame === 'function') {
            window.requestAnimationFrame(renderFn);
          } else {
            renderFn();
          }
        }

        function processSseEvent(rawEvent) {
          var lines = rawEvent.split('\n');
          var dataLines = [];
          for (var i = 0; i < lines.length; i++) {
            var ln = lines[i];
            if (ln.indexOf('data:') === 0) {
              dataLines.push(ln.slice(5).trimStart());
            }
          }
          if (dataLines.length === 0) return;
          var jsonStr = dataLines.join('\n');
          var evt;
          try { evt = JSON.parse(jsonStr); } catch (e) { return; }
          if (!evt || typeof evt !== 'object') return;

          if (evt.type === 'status') {
            if (typing && typing.label && evt.text) typing.label.textContent = asText(evt.text);
            return;
          }
          if (evt.type === 'reset') {
            accumulated = '';
            while (textEl.firstChild) textEl.removeChild(textEl.firstChild);
            return;
          }
          if (evt.type === 'delta') {
            var chunk = asText(evt.text);
            if (chunk) {
              accumulated += chunk;
              scheduleRender();
            }
            return;
          }
          if (evt.type === 'error') {
            finished = true;
            if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
            setStatus(asText(evt.message) || 'Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.');
            return;
          }
          if (evt.type === 'done') {
            finished = true;
            var finalText = asText(evt.message) || asText(evt.answer) || accumulated;
            renderRichMarkdown(textEl, finalText);

            var citations = Array.isArray(evt.citations) ? evt.citations : [];
            if (citations.length > 0) {
              var citationNode = renderCitations(citations);
              if (citationNode) assistantWrap.appendChild(citationNode);
            }
            var productCards = Array.isArray(evt.productCards) ? evt.productCards : [];
            if (productCards.length > 0) {
              var cardNode = renderProductCards(productCards);
              if (cardNode) assistantWrap.appendChild(cardNode);
            }
            setStatus('');
            scrollToBottom();
          }
        }

        function readLoop() {
          return reader.read().then(function (step) {
            if (step.done) {
              if (sseBuffer.trim()) processSseEvent(sseBuffer);
              if (!finished) {
                if (accumulated) {
                  renderRichMarkdown(textEl, accumulated);
                  setStatus('');
                } else {
                  if (assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
                  setStatus('Trợ lý AI không trả về nội dung hợp lệ.');
                }
              }
              return;
            }
            sseBuffer += decoder.decode(step.value, { stream: true });
            var normalized = sseBuffer.replace(/\r\n/g, '\n');
            var sepIdx;
            while ((sepIdx = normalized.indexOf('\n\n')) !== -1) {
              var block = normalized.slice(0, sepIdx);
              normalized = normalized.slice(sepIdx + 2);
              processSseEvent(block);
            }
            sseBuffer = normalized;
            return readLoop();
          });
        }

        return readLoop();
      });
    }

    requestPromise.catch(function (err) {
      if (assistantWrap && assistantWrap.parentNode) assistantWrap.parentNode.removeChild(assistantWrap);
      if (err && err.name === 'AbortError') {
        setStatus('Đã dừng phản hồi.');
      } else {
        setStatus('Không kết nối được tới trợ lý AI. Vui lòng kiểm tra mạng và thử lại.');
      }
    }).then(function () {
      if (newBtn) newBtn._abortActiveStream = null;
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
    if (!newBtn || disabled || newBusy) return;
    if (sending) {
      if (typeof newBtn._abortActiveStream === 'function') {
        newBtn._abortActiveStream();
      }
      return;
    }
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
    try { fab.focus(); } catch (e) { }
  }

  function setExpanded(expanded) {
    if (!panel) return;
    panel.classList.toggle('ai-chat-panel--expanded', !!expanded);
    if (expandBtn) {
      expandBtn.setAttribute('aria-pressed', expanded ? 'true' : 'false');
      expandBtn.setAttribute('aria-label', expanded ? 'Thu gọn khung chat' : 'Phóng to khung chat');
      var icon = expandBtn.querySelector('i');
      if (icon) {
        icon.className = expanded ? 'bi bi-arrows-angle-contract' : 'bi bi-arrows-angle-expand';
      }
    }
    try {
      window.sessionStorage.setItem('aiChatExpanded', expanded ? '1' : '0');
    } catch (e) { }
  }

  try {
    if (window.sessionStorage.getItem('aiChatExpanded') === '1') {
      setExpanded(true);
    }
  } catch (e) { }

  fab.addEventListener('click', function () {
    if (isPanelOpen()) closePanel();
    else openPanel();
  });

  if (expandBtn) {
    expandBtn.addEventListener('click', function () {
      setExpanded(!panel.classList.contains('ai-chat-panel--expanded'));
      scrollToBottom();
    });
  }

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
