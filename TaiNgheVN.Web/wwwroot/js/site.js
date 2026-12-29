// ===== TaiNgheVN — "Clean Tech" Client-side Scripts =====

// Image preview for file upload inputs
function previewImage(input) {
    const preview = document.getElementById('imagePreview');
    const previewImg = document.getElementById('previewImg');

    if (input.files && input.files[0]) {
        const reader = new FileReader();
        reader.onload = function (e) {
            previewImg.src = e.target.result;
            preview.classList.remove('d-none');
        };
        reader.readAsDataURL(input.files[0]);
    } else {
        preview.classList.add('d-none');
    }
}

// Gallery preview for multi-file upload inputs
function previewGalleryFiles(input) {
    var container = document.getElementById('galleryPreview');
    if (!container) return;
    container.innerHTML = '';
    if (!input.files || !input.files.length) return;
    Array.from(input.files).forEach(function(file) {
        var reader = new FileReader();
        reader.onload = function(e) {
            var img = document.createElement('img');
            img.src = e.target.result;
            img.className = 'gallery-preview-thumb';
            container.appendChild(img);
        };
        reader.readAsDataURL(file);
    });
}

// CSP-safe delegated handlers for Razor markup: data-confirm on forms / data-auto-submit on selects.
document.addEventListener('submit', function (e) {
    var form = e.target;
    if (!form || !form.getAttribute) return;
    var message = form.getAttribute('data-confirm');
    if (message && !window.confirm(message)) {
        e.preventDefault();
        e.stopImmediatePropagation();
    }
}, true);

document.addEventListener('change', function (e) {
    var el = e.target;
    if (el && el.matches && el.matches('[data-auto-submit]') && el.form) {
        el.form.submit();
    }
});

document.addEventListener('DOMContentLoaded', function () {
    // ===== FLOATING GLASS NAVBAR — Scroll behavior =====
    var navbar = document.getElementById('mainNavbar');
    if (navbar) {
        var scrollThreshold = 60;
        var ticking = false;
        function updateNavbar() {
            if (window.scrollY > scrollThreshold) {
                navbar.classList.add('scrolled');
            } else {
                navbar.classList.remove('scrolled');
            }
            ticking = false;
        }
        window.addEventListener('scroll', function () {
            if (!ticking) {
                window.requestAnimationFrame(updateNavbar);
                ticking = true;
            }
        }, { passive: true });
        updateNavbar(); // initial check
    }

    // Auto-dismiss alerts after 6 seconds
    document.querySelectorAll('.alert-dismissible').forEach(function (alert) {
        setTimeout(function () {
            var bsAlert = bootstrap.Alert.getOrCreateInstance(alert);
            bsAlert.close();
        }, 6000);
    });

    // Active nav link highlighting
    var currentPath = window.location.pathname.toLowerCase();
    document.querySelectorAll('.site-nav .nav-link, .site-nav__links a').forEach(function (link) {
        var href = link.getAttribute('href');
        if (!href) return;
        var hrefLower = href.toLowerCase();
        if (hrefLower !== '/' && currentPath.startsWith(hrefLower)) {
            link.classList.add('active');
        } else if (hrefLower === '/' && currentPath === '/') {
            link.classList.add('active');
        }
    });

    // Compare badge counter — reads CompareProducts cookie
    updateCompareBadge();

    // Toast auto-dismiss (server-rendered toasts)
    document.querySelectorAll('.toast-notification').forEach(function (t) {
        window.requestAnimationFrame(function () {
            t.classList.add('is-visible');
        });
        setTimeout(function () {
            dismissToast(t);
        }, 5000);
    });
});

// ===== COMPARE BADGE & STATE =====
function getCompareIds() {
    var match = document.cookie.match(/(?:^|;\s*)CompareProducts=([^;]*)/);
    if (!match) return [];
    try {
        var ids = JSON.parse(decodeURIComponent(match[1]));
        return Array.isArray(ids)
            ? ids.map(function (id) { return parseInt(id, 10); }).filter(function (id) { return Number.isInteger(id) && id > 0; })
            : [];
    } catch (_) {
        return [];
    }
}

function getCompareCount() {
    return getCompareIds().length;
}

function updateCompareBadge() {
    var count = getCompareCount();
    var badge = document.getElementById('compareBadgeNav');
    if (badge) {
        badge.textContent = count;
        badge.classList.toggle('d-none', count === 0);
    }
}

function syncCompareButtons() {
    var ids = getCompareIds();
    document.querySelectorAll('.js-compare-toggle[data-product-id]').forEach(function (btn) {
        var pid = parseInt(btn.dataset.productId, 10);
        var active = Number.isInteger(pid) && ids.includes(pid);
        btn.classList.toggle('active', active);
        btn.setAttribute('aria-pressed', active ? 'true' : 'false');
        btn.setAttribute('title', active ? 'Xóa khỏi so sánh' : 'Thêm vào so sánh');
        var label = btn.querySelector('.js-compare-label');
        if (label) {
            label.textContent = active ? 'Đã so sánh' : 'So sánh';
        }
    });
}

// ===== TOAST NOTIFICATIONS =====
function dismissToast(toast) {
    if (!toast || toast.dataset.dismissed === '1') return;
    toast.dataset.dismissed = '1';
    var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    if (reduceMotion) {
        toast.remove();
        return;
    }
    toast.classList.remove('is-visible');
    toast.classList.add('is-leaving');
    var removed = false;
    function finalize() {
        if (removed) return;
        removed = true;
        toast.remove();
    }
    toast.addEventListener('transitionend', finalize, { once: true });
    setTimeout(finalize, 380);
}

function showToast(message, type) {
    type = type || 'success';
    var iconMap = {
        success: 'bi-check-circle-fill',
        error: 'bi-exclamation-triangle-fill',
        warning: 'bi-exclamation-circle-fill',
        info: 'bi-info-circle-fill'
    };
    var container = document.getElementById('toastContainer');
    if (!container) return;

    var toast = document.createElement('div');
    toast.className = 'toast-notification toast-' + type;
    var icon = document.createElement('i');
    icon.className = 'bi ' + (iconMap[type] || iconMap.info);
    var text = document.createElement('span');
    text.textContent = message;
    var close = document.createElement('button');
    close.type = 'button';
    close.className = 'toast-close';
    close.setAttribute('aria-label', 'Đóng');
    close.innerHTML = '&times;';
    toast.appendChild(icon);
    toast.appendChild(text);
    toast.appendChild(close);
    container.appendChild(toast);

    window.requestAnimationFrame(function () {
        window.requestAnimationFrame(function () {
            if (toast.dataset.dismissed !== '1') {
                toast.classList.add('is-visible');
            }
        });
    });

    var timer = setTimeout(function () { dismissToast(toast); }, 5000);
    close.addEventListener('click', function () {
        clearTimeout(timer);
        dismissToast(toast);
    });
}

// ===== BACK TO TOP BUTTON =====
(function () {
    var btn = document.getElementById('btnBackToTop');
    if (!btn) return;
    var threshold = 400;

    window.addEventListener('scroll', function () {
        if (window.scrollY > threshold) {
            btn.classList.add('visible');
        } else {
            btn.classList.remove('visible');
        }
    }, { passive: true });

    btn.addEventListener('click', function () {
        if (window.__tnvnLenis) {
            window.__tnvnLenis.scrollTo(0, { duration: 1.05 });
        } else {
            window.scrollTo({ top: 0, behavior: 'smooth' });
        }
    });
})();

// =========================================================================
// ====== NEW FEATURES & MINIMALISM ANIMATIONS ======
// =========================================================================

document.addEventListener('DOMContentLoaded', function () {
    
    // --- 1. RIPPLE EFFECT ---
    document.querySelectorAll('.ripple-btn').forEach(btn => {
        btn.addEventListener('mousedown', function (e) {
            const rect = this.getBoundingClientRect();
            const x = e.clientX - rect.left;
            const y = e.clientY - rect.top;
            this.style.setProperty('--ripple-x', x + 'px');
            this.style.setProperty('--ripple-y', y + 'px');
        });
    });

    // --- 2. SKELETON LOADING REMOVAL ---
    // Remove skeletons after realistic content loading
    setTimeout(() => {
        document.querySelectorAll('.skeleton-box:not(.skeleton-box-ignore)').forEach(el => {
            el.classList.remove('skeleton-box');
        });
    }, 800);

    // --- 3. LIVE SEARCH (Expanding Pill + JSON SearchSuggest) ---
    const searchInput = document.getElementById('liveSearchInput');
    const searchDropdown = document.getElementById('liveSearchDropdown');
    const searchBox = searchInput ? searchInput.closest('.site-search') : null;
    const navMenu = searchInput ? searchInput.closest('.site-nav__menu') : null;
    const searchHint = searchBox ? searchBox.querySelector('.site-search__hint') : null;
    let searchTimeout, searchAbort, activeIdx = -1;
    const quickQueries = ['Sony', 'Bose', 'Sennheiser', 'AirPods', 'IEM', 'FiiO'];
    // SSOT với BE (ProductSuggestionService.MinQueryLength = 2): chỉ gọi live-search API khi đủ 2 ký tự.
    const minSearchQueryLength = 2;

    function escapeHtml(s) { return String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])); }

    if (searchInput && searchDropdown) {
        function quickChipsMarkup() {
            return `<div class="live-search-chips">
                    ${quickQueries.map(q => `<button type="button" class="live-search-chip" data-quick-q="${escapeHtml(q)}">${escapeHtml(q)}</button>`).join('')}
                </div>`;
        }

        function renderQuickChips() {
            searchDropdown.innerHTML = `
                <div class="live-search-section-label">Tìm nhanh phổ biến</div>
                ${quickChipsMarkup()}`;
            searchDropdown.classList.add('show');
            searchInput.setAttribute('aria-expanded', 'true');
        }

        function renderMinLengthState() {
            searchDropdown.innerHTML = `
                <div class="live-search-empty">Nhập thêm ký tự để tìm kiếm…</div>
                <div class="live-search-section-label">Tìm nhanh phổ biến</div>
                ${quickChipsMarkup()}`;
            searchDropdown.classList.add('show');
            searchInput.setAttribute('aria-expanded', 'true');
        }

        function expandSearch() {
            if (searchBox) searchBox.classList.add('is-expanded');
            if (navMenu) navMenu.classList.add('is-search-open');
            if (searchHint) searchHint.textContent = 'ESC';
            const q = searchInput.value.trim();
            if (q.length >= minSearchQueryLength) {
                if (searchDropdown.children.length > 0) {
                    searchDropdown.classList.add('show');
                    searchInput.setAttribute('aria-expanded', 'true');
                } else {
                    triggerSearch(q);
                }
            } else if (q.length > 0) {
                triggerSearch(q);
            } else {
                renderQuickChips();
            }
        }

        function collapseSearch() {
            if (searchBox) searchBox.classList.remove('is-expanded');
            if (navMenu) navMenu.classList.remove('is-search-open');
            if (searchHint) searchHint.textContent = '/';
            searchDropdown.classList.remove('show');
            searchInput.setAttribute('aria-expanded', 'false');
            activeIdx = -1;
        }

        function triggerSearch(query) {
            clearTimeout(searchTimeout);
            if (searchAbort) searchAbort.abort();
            activeIdx = -1;
            if (query.length === 0) {
                renderQuickChips();
                return;
            }
            if (query.length < minSearchQueryLength) {
                renderMinLengthState();
                return;
            }
            searchTimeout = setTimeout(async () => {
                searchDropdown.innerHTML = '<div class="live-search-empty"><div class="spinner-border spinner-border-sm text-primary me-1"></div> Đang tìm sản phẩm...</div>';
                searchDropdown.classList.add('show');
                searchInput.setAttribute('aria-expanded', 'true');
                searchAbort = new AbortController();
                try {
                    const [res1, res2] = await Promise.all([
                        fetch(`/Products/SearchSuggest?q=${encodeURIComponent(query)}&limit=6`, { signal: searchAbort.signal }),
                        fetch(`/api/suggest?q=${encodeURIComponent(query)}&limit=6`, { signal: searchAbort.signal }).catch(() => null)
                    ]);
                    const items = await res1.json();
                    let semantic = [];
                    try { const j = res2 ? await res2.json() : null; semantic = j?.items ?? []; } catch { semantic = []; }
                    const seen = new Set((items || []).map(p => p.id));
                    const extra = (semantic || []).filter(p => !seen.has(p.id)).slice(0, 3)
                        .map(p => ({ ...p, name: p.name, priceFormatted: p.priceFormatted }));
                    const merged = [...(items || []), ...extra];
                    if (!merged || merged.length === 0) {
                        searchDropdown.innerHTML = `<div class="live-search-empty">Không tìm thấy “${escapeHtml(query)}”. Nhấn Enter để tìm nâng cao.</div>`;
                        return;
                    }
                    searchDropdown.innerHTML =
                        `<div class="live-search-section-label">Gợi ý sản phẩm (${merged.length})</div>` +
                        merged.map((p, i) => `
                        <a href="${p.url}" class="live-search-item${i === activeIdx ? ' active' : ''}" data-idx="${i}" role="option">
                            ${p.imageUrl ? `<img src="${p.imageUrl}" alt="" width="42" height="42" />` : `<span class="live-search-noimg"><i class="bi bi-headphones"></i></span>`}
                            <div class="live-search-info">
                                <span class="live-search-title">${escapeHtml(p.name)}</span>
                                <span class="live-search-price">${p.priceFormatted}${p.originalPriceFormatted ? ` <s class="text-muted small">${p.originalPriceFormatted}</s>` : ``}</span>
                            </div>
                        </a>`).join('') +
                        `<a href="/Products?keyword=${encodeURIComponent(query)}" class="live-search-item live-search-all">Xem tất cả kết quả cho “${escapeHtml(query)}” →</a>`;
                } catch (err) {
                    if (err.name !== 'AbortError') searchDropdown.innerHTML = '<div class="live-search-empty">Lỗi tìm kiếm. Nhấn Enter để thử lại.</div>';
                }
            }, 160);
        }

        if (searchBox) {
            searchBox.addEventListener('click', function (e) {
                if (e.target === searchHint && searchBox.classList.contains('is-expanded')) {
                    e.stopPropagation();
                    searchInput.blur();
                    collapseSearch();
                    return;
                }
                if (!e.target.closest('.live-search-dropdown')) {
                    searchInput.focus();
                }
            });
        }

        searchInput.addEventListener('focus', expandSearch);
        searchInput.addEventListener('input', function () {
            if (searchBox && !searchBox.classList.contains('is-expanded')) expandSearch();
            triggerSearch(this.value.trim());
        });

        searchDropdown.addEventListener('click', function (e) {
            const chip = e.target.closest('[data-quick-q]');
            if (chip) {
                e.preventDefault();
                const q = chip.getAttribute('data-quick-q') || '';
                searchInput.value = q;
                searchInput.focus();
                triggerSearch(q);
            }
        });

        searchInput.addEventListener('keydown', function(e) {
            const items = searchDropdown.querySelectorAll('.live-search-item[data-idx]');
            if (e.key === 'Escape') {
                e.preventDefault();
                searchInput.blur();
                collapseSearch();
                return;
            }
            if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                if (!items.length) return;
                e.preventDefault();
                activeIdx = e.key === 'ArrowDown' ? Math.min(activeIdx + 1, items.length - 1) : Math.max(activeIdx - 1, 0);
                items.forEach((el, i) => el.classList.toggle('active', i === activeIdx));
                searchInput.setAttribute('aria-expanded', 'true');
            } else if (e.key === 'Enter' && activeIdx >= 0 && items[activeIdx]) {
                e.preventDefault();
                window.location.href = items[activeIdx].getAttribute('href');
            }
        });

        // Collapse on click outside
        document.addEventListener('click', function(e) {
            if (searchBox && !searchBox.contains(e.target)) {
                collapseSearch();
            }
        });

        // Enter to search
        searchInput.addEventListener('keypress', function(e) {
            if (e.key === 'Enter' && activeIdx < 0) {
                window.location.href = `/Products?keyword=${encodeURIComponent(this.value.trim())}`;
            }
        });
    }

    // --- 5. STICKY COMPARE BAR ---
    function checkStickyCompare() {
        const compareBar = document.getElementById('stickyCompareBar');
        if (!compareBar) return;
        const count = getCompareCount();
        // Ẩn thanh so sánh nổi ở các trang đã có luồng giỏ/thanh toán/tài khoản hoặc
        // trang chi tiết mobile (đã có sticky buy bar) để không che CTA chính.
        const path = (window.location.pathname || '').toLowerCase();
        const excludedRoute = /^\/(cart|checkout|compare|account|admin|wishlist|returns|addresses)(\/|$)/.test(path);
        const mobileBuyBarConflict = !!document.getElementById('stickyBuyBar')
            && window.matchMedia('(max-width: 767.98px)').matches;
        if (count > 0 && !excludedRoute && !mobileBuyBarConflict) {
            compareBar.classList.add('show');
            // Update slots visually
            const slots = document.querySelectorAll('.compare-preview-slot');
            slots.forEach((slot, idx) => {
                if (idx < count) {
                    slot.classList.add('filled');
                    slot.innerHTML = `<i class="bi bi-check2 text-primary"></i>`;
                } else {
                    slot.classList.remove('filled');
                    slot.innerHTML = `<i class="bi bi-plus text-muted"></i>`;
                }
            });
        } else {
            compareBar.classList.remove('show');
        }
    }
    let compareResizeTimer = null;
    window.addEventListener('resize', function () {
        clearTimeout(compareResizeTimer);
        compareResizeTimer = setTimeout(checkStickyCompare, 150);
    });
    
    function syncCompareUI() {
        updateCompareBadge();
        checkStickyCompare();
        syncCompareButtons();
    }
    window.syncCompareUI = syncCompareUI;

    // Poll compare cookie or override AddToCompare
    syncCompareUI();
    const originalShowToast = window.showToast;
    window.showToast = function(msg, type) {
        originalShowToast(msg, type);
        syncCompareUI(); // Re-check whenever a toast is shown (likely an action occurred)
    };

    if(document.getElementById('btnClearCompare')) {
        document.getElementById('btnClearCompare').addEventListener('click', function() {
            fetch('/Compare/ClearJson', { method: 'POST', headers: { 'RequestVerificationToken': getCsrfToken(), 'X-Requested-With': 'XMLHttpRequest' } })
                .then((res) => {
                    if (!res.ok) throw new Error('HTTP ' + res.status);
                    return res.json();
                })
                .then((data) => {
                    document.cookie = "CompareProducts=; expires=Thu, 01 Jan 1970 00:00:00 UTC; path=/;";
                    syncCompareUI();
                    showToast((data && data.message) || 'Đã xoá danh sách so sánh', 'success');
                })
                .catch(() => showToast('Không thể xoá danh sách so sánh', 'error'));
        });
    }

    // --- 6. OFFCANVAS CART LOADING (JSON, no HTML parse) ---
    function getCsrfToken() {
        const t = document.querySelector('input[name="__RequestVerificationToken"]');
        return t ? t.value : '';
    }
    function updateCartBadge(count) {
        const badge = document.getElementById('cartBadgeNav');
        if (!badge) return;
        const prev = parseInt(badge.textContent || '0', 10) || 0;
        const n = parseInt(count, 10) || 0;
        badge.textContent = n;
        badge.classList.toggle('d-none', n <= 0);
        if (n > 0 && n !== prev) {
            badge.classList.remove('is-popping');
            void badge.offsetWidth;
            badge.classList.add('is-popping');
            badge.addEventListener('animationend', function () {
                badge.classList.remove('is-popping');
            }, { once: true });
        }
    }
    function safeJson(res) {
        return res.text().then(function (t) {
            let data = null;
            try { data = t ? JSON.parse(t) : null; } catch (e) { data = null; }
            if (!res.ok) {
                const msg = (data && data.message) ? data.message : (res.status === 401 ? 'Phiên đăng nhập đã hết hạn, vui lòng tải lại trang.' : 'Có lỗi xảy ra, vui lòng thử lại.');
                return { ok: false, data: data || { success: false, message: msg } };
            }
            return { ok: true, data: data || { success: false, message: 'Phản hồi không hợp lệ.' } };
        });
    }
    function postCartJson(url, params) {
        return fetch(url, {
            method: 'POST',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded',
                'RequestVerificationToken': getCsrfToken(),
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: new URLSearchParams(params)
        }).then(function (res) { return res.json(); });
    }
    async function refreshMiniCart() {
        const container = document.getElementById('minicartItemsContainer');
        const totalEl = document.getElementById('minicartTotal');
        if (!container) return;
        try {
            const res = await fetch('/Cart/MiniCartJson', { headers: { 'X-Requested-With': 'XMLHttpRequest' } });
            if (!res.ok) throw new Error('HTTP ' + res.status);
            const data = await res.json();
            const cart = data.cart || data;
            updateCartBadge(cart.itemCount || 0);
            const subtotalEl = document.getElementById('minicartSubtotal');
            const memberRow = document.getElementById('minicartMemberRow');
            const memberPctEl = document.getElementById('minicartMemberPercent');
            const memberAmountEl = document.getElementById('minicartMemberDiscount');
            const couponRow = document.getElementById('minicartCouponRow');
            const couponCodeEl = document.getElementById('minicartCouponCode');
            const couponAmountEl = document.getElementById('minicartCouponDiscount');
            if (!cart.items || cart.items.length === 0) {
                container.innerHTML = `<div class="text-center py-5 text-muted"><i class="bi bi-cart-x fs-1"></i><p class="mt-2">Giỏ hàng trống</p></div>`;
                if (subtotalEl) subtotalEl.innerText = '0₫';
                if (memberRow) memberRow.classList.add('d-none');
                if (couponRow) couponRow.classList.add('d-none');
                if (totalEl) totalEl.innerText = '0₫';
                return;
            }
            container.innerHTML = cart.items.map(it => `
                <div class="d-flex mb-3 align-items-center" data-pid="${it.productId}" data-vid="${it.variantId}">
                    ${it.imageUrl ? `<img src="${escapeHtml(it.imageUrl)}" width="60" height="60" class="rounded me-3 border mini-cart-thumb" alt="" />` : `<div class="rounded me-3 border d-flex align-items-center justify-content-center mini-cart-thumb-placeholder"><i class="bi bi-headphones"></i></div>`}
                    <div class="flex-grow-1">
                        <h6 class="mb-0 fs-6 text-truncate mini-cart-name">${escapeHtml(it.productName)}</h6>
                        ${it.variantInfo ? `<span class="variant-pill variant-pill--sm"><i class="bi bi-sliders2" aria-hidden="true"></i><span>${escapeHtml(it.variantInfo)}</span></span>` : ``}
                        <div class="fw-bold mini-cart-price">${escapeHtml(it.unitPriceFormatted)}</div>
                        <div class="d-flex align-items-center gap-1 mt-1">
                            <button class="btn btn-sm btn-outline-secondary mini-qty" data-act="dec" aria-label="Giảm">−</button>
                            <span class="mx-1 small fw-bold">x${it.quantity}</span>
                            <button class="btn btn-sm btn-outline-secondary mini-qty" data-act="inc" aria-label="Tăng">+</button>
                            <button class="btn btn-sm btn-link text-danger mini-remove p-0 ms-1" aria-label="Xóa"><i class="bi bi-trash3"></i></button>
                        </div>
                    </div>
                    <div class="text-end ms-2 fw-bold small">${escapeHtml(it.subtotalFormatted)}</div>
                </div>`).join('');
            if (subtotalEl) subtotalEl.innerText = cart.subtotalFormatted || '0₫';
            const memberAmount = Number(cart.membershipDiscountAmount || 0);
            if (memberRow) memberRow.classList.toggle('d-none', memberAmount <= 0);
            if (memberPctEl) memberPctEl.innerText = String(cart.membershipDiscountPercent || 0);
            if (memberAmountEl) memberAmountEl.innerText = '-' + (cart.membershipDiscountFormatted || '0 ₫');
            const couponAmount = Number(cart.couponAmount || 0);
            const hasCoupon = couponAmount > 0 && !!cart.couponCode;
            if (couponRow) couponRow.classList.toggle('d-none', !hasCoupon);
            if (couponCodeEl) couponCodeEl.textContent = cart.couponCode || '';
            if (couponAmountEl) couponAmountEl.innerText = '-' + (cart.couponDiscountFormatted || '0 ₫');
            if (totalEl) totalEl.innerText = cart.finalTotalFormatted || cart.goodsTotalFormatted || cart.subtotalFormatted || '0₫';
        } catch {
            container.innerHTML = '<div class="text-danger text-center mt-3">Lỗi tải giỏ hàng</div>';
        }
    }
    function isCheckoutPage() {
        return window.location.pathname.toLowerCase().startsWith('/checkout');
    }
    // Chỉ bind 1 lần trên container (listener ủy quyền theo click, không gắn lại sau mỗi lần render)
    function bindMiniCartActions() {
        const container = document.getElementById('minicartItemsContainer');
        if (!container || container.dataset.bound) return;
        container.dataset.bound = '1';
        container.addEventListener('click', async (e) => {
            const row = e.target.closest('[data-pid]');
            if (!row) return;
            const pid = row.dataset.pid, vid = row.dataset.vid || 0;
            const qtyEl = row.querySelector('span.mx-1');
            let qty = parseInt((qtyEl?.innerText || 'x1').replace(/\D/g, '')) || 1;
            if (e.target.closest('.mini-remove')) {
                let data = null;
                try { data = await postCartJson('/Cart/RemoveJson', { productId: pid, variantId: vid }); } catch (err) { data = null; }
                if (data && data.success) {
                    if (window.showToast) showToast(data.message || 'Đã xóa khỏi giỏ.', 'success');
                    if (isCheckoutPage()) { window.location.reload(); return; }
                } else if (window.showToast) {
                    showToast((data && data.message) || 'Không thể xóa sản phẩm.', 'error');
                }
                await refreshMiniCart();
                return;
            }
            const btn = e.target.closest('.mini-qty');
            if (!btn) return;
            qty = btn.dataset.act === 'inc' ? qty + 1 : qty - 1;
            let data = null;
            try { data = await postCartJson('/Cart/UpdateQuantityJson', { productId: pid, variantId: vid, quantity: qty }); } catch (err) { data = null; }
            if (!data || !data.success) {
                if (window.showToast) showToast((data && data.message) || 'Không thể cập nhật số lượng.', 'error');
            } else if (isCheckoutPage()) {
                window.location.reload();
                return;
            }
            await refreshMiniCart();
        });
    }
    window.refreshMiniCart = refreshMiniCart;
    bindMiniCartActions();
    const minicartOffcanvas = document.getElementById('minicartOffcanvas');
    if (minicartOffcanvas) {
        minicartOffcanvas.addEventListener('show.bs.offcanvas', function () {
            const container = document.getElementById('minicartItemsContainer');
            if (container && !container.dataset.bound) {
                container.innerHTML = '<div class="text-center py-5"><div class="spinner-border text-primary" role="status"></div></div>';
            }
            refreshMiniCart();
        });
    }

    // --- 7. SHARED 2-WAY VARIANT PICKER (SSOT for Details + QuickView) ---
    window.TaiNgheVariantPicker = (function () {
        function pickBestVariant(list) {
            if (!Array.isArray(list) || list.length === 0) return null;
            var sorted = list.slice().sort(function (a, b) {
                var aIn = Number(a.stock || 0) > 0 ? 1 : 0;
                var bIn = Number(b.stock || 0) > 0 ? 1 : 0;
                if (aIn !== bIn) return bIn - aIn;
                return Number(a.price || 0) - Number(b.price || 0);
            });
            return sorted[0];
        }

        function init(cfg) {
            var variants = Array.isArray(cfg.variants) ? cfg.variants : [];
            var colorBtns = Array.prototype.slice.call(cfg.colorBtns || []);
            var optionBtns = Array.prototype.slice.call(cfg.optionBtns || []);
            var selectedColor = cfg.initialColor || null;
            var selectedOption = cfg.initialOption || null;
            var onChange = typeof cfg.onChange === 'function' ? cfg.onChange : function () { };

            if (optionBtns.length === 0 && selectedColor) {
                var cm = variants.find(function (v) { return v.color === selectedColor; });
                selectedOption = cm ? cm.optionName : 'Mặc định';
            }

            function findMatch(c, o) {
                if (!c || !o) return null;
                return variants.find(function (v) { return v.color === c && v.optionName === o; }) || null;
            }

            function syncUi() {
                colorBtns.forEach(function (btn) {
                    var c = btn.dataset.color || '';
                    var active = c === selectedColor;
                    btn.classList.toggle('active', active);
                    btn.setAttribute('aria-pressed', active ? 'true' : 'false');
                    var compatible = !selectedOption || variants.some(function (v) {
                        return v.color === c && v.optionName === selectedOption;
                    });
                    btn.classList.toggle('is-alt-combo', !compatible);
                    if (!compatible) {
                        btn.setAttribute('title', 'Màu này đi kèm tùy chọn khác — bấm để tự chuyển');
                    } else {
                        btn.removeAttribute('title');
                    }
                });

                optionBtns.forEach(function (btn) {
                    var o = btn.dataset.option || '';
                    var active = o === selectedOption;
                    btn.classList.toggle('active', active);
                    btn.setAttribute('aria-pressed', active ? 'true' : 'false');
                    var compatible = !selectedColor || variants.some(function (v) {
                        return v.color === selectedColor && v.optionName === o;
                    });
                    btn.classList.toggle('is-alt-combo', !compatible);
                    btn.disabled = false;
                    btn.classList.remove('opacity-50');
                    if (!compatible) {
                        btn.setAttribute('title', 'Tùy chọn này có ở màu khác — bấm để tự chuyển màu');
                    } else {
                        btn.removeAttribute('title');
                    }
                });

                var match = findMatch(selectedColor, selectedOption);
                onChange({ color: selectedColor, option: selectedOption, match: match });
            }

            function selectColor(color) {
                var hadOption = !!selectedOption;
                selectedColor = color;
                var forColor = variants.filter(function (v) { return v.color === selectedColor; });
                if (optionBtns.length === 0) {
                    selectedOption = forColor.length ? forColor[0].optionName : 'Mặc định';
                } else if (!findMatch(selectedColor, selectedOption)) {
                    if (forColor.length === 1) {
                        selectedOption = forColor[0].optionName;
                    } else if (hadOption && forColor.length > 0) {
                        var best = pickBestVariant(forColor);
                        selectedOption = best ? best.optionName : null;
                    } else {
                        selectedOption = null;
                    }
                }
                syncUi();
            }

            function selectOption(option) {
                var hadColor = !!selectedColor;
                selectedOption = option;
                var forOption = variants.filter(function (v) { return v.optionName === selectedOption; });
                if (!findMatch(selectedColor, selectedOption)) {
                    if (forOption.length === 1) {
                        selectedColor = forOption[0].color;
                    } else if (hadColor && forOption.length > 0) {
                        var best = pickBestVariant(forOption);
                        selectedColor = best ? best.color : null;
                    } else {
                        selectedColor = null;
                    }
                }
                syncUi();
            }

            colorBtns.forEach(function (btn) {
                btn.addEventListener('click', function () {
                    selectColor(btn.dataset.color || null);
                });
            });

            optionBtns.forEach(function (btn) {
                btn.addEventListener('click', function () {
                    selectOption(btn.dataset.option || null);
                });
            });

            if (selectedColor && !findMatch(selectedColor, selectedOption)) {
                var initForColor = variants.filter(function (v) { return v.color === selectedColor; });
                if (initForColor.length === 1) {
                    selectedOption = initForColor[0].optionName;
                } else if (selectedOption && initForColor.length > 0) {
                    var initBest = pickBestVariant(initForColor);
                    selectedOption = initBest ? initBest.optionName : null;
                }
            }

            syncUi();

            return {
                selectColor: selectColor,
                selectOption: selectOption,
                getState: function () {
                    return { color: selectedColor, option: selectedOption, match: findMatch(selectedColor, selectedOption) };
                }
            };
        }

        return { init: init, pickBestVariant: pickBestVariant };
    })();

    // --- 7b. QUICK VIEW & MANDATORY VARIANT PICKER (single global handler, reuse modal instance) ---
    function openQuickViewModal(url, titleText) {
        const modalEl = document.getElementById('quickViewModal');
        const body = document.getElementById('quickViewModalBody');
        const titleEl = document.getElementById('quickViewLabel');
        if (!modalEl || !body || !url) {
            if (url) window.location.href = url.replace(/\/QuickView\?id=(\d+).*/, '/Details/$1');
            return;
        }
        if (titleEl) titleEl.textContent = titleText || 'Xem nhanh sản phẩm';
        body.innerHTML = '<div class="d-flex justify-content-center p-5"><div class="spinner-border text-primary" role="status"></div></div>';
        bootstrap.Modal.getOrCreateInstance(modalEl).show();
        fetch(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(res => {
                if (!res.ok) throw new Error('HTTP ' + res.status);
                return res.text();
            })
            .then(html => {
                body.innerHTML = html;
                syncCompareUI();
                initQuickViewVariants(body, modalEl);
            })
            .catch(() => {
                const fallbackUrl = url.replace(/\/QuickView\?id=(\d+).*/, '/Details/$1');
                body.innerHTML = '<div class="p-4 text-center text-danger">Không tải được. <a href="' + escapeHtml(fallbackUrl) + '">Mở trang chi tiết</a></div>';
            });
    }

    function initQuickViewVariants(container, modalEl) {
        const root = container.querySelector('.js-qv-root');
        if (!root) return;

        const hasVariants = root.dataset.hasVariants === 'true';
        const intent = root.dataset.intent || '';
        const lowStockThreshold = parseInt(root.dataset.lowStockThreshold || '5', 10) || 5;
        const addForm = root.querySelector('.js-qv-add-form');
        const addBtn = root.querySelector('.js-qv-add-btn');
        const buyNowBtn = root.querySelector('.js-qv-buynow-btn');
        const variantIdInput = root.querySelector('.js-qv-variant-id');

        if (hasVariants) {
            let variants = [];
            try {
                variants = JSON.parse(root.dataset.variants || '[]');
            } catch (_) {
                variants = [];
            }

            const colorBtns = root.querySelectorAll('.js-qv-color-btn');
            const optionBtns = root.querySelectorAll('.js-qv-option-btn');
            const priceEl = root.querySelector('.js-qv-price');
            const origPriceEl = root.querySelector('.js-qv-orig-price');
            const discountEl = root.querySelector('.js-qv-discount');
            const stockBadgeEl = root.querySelector('.js-qv-stock-badge');
            const promptEl = root.querySelector('.js-qv-prompt');
            const promptTextEl = root.querySelector('.js-qv-prompt-text');
            const skuWrapEl = root.querySelector('.js-qv-sku-wrap');
            const skuEl = root.querySelector('.js-qv-sku');

            const activeColor = root.querySelector('.js-qv-color-btn.active');
            const activeOpt = root.querySelector('.js-qv-option-btn.active');

            window.TaiNgheVariantPicker.init({
                variants: variants,
                colorBtns: colorBtns,
                optionBtns: optionBtns,
                initialColor: activeColor ? (activeColor.dataset.color || null) : null,
                initialOption: activeOpt ? (activeOpt.dataset.option || null) : null,
                onChange: function (state) {
                    const match = state.match;
                    if (!match) {
                        if (variantIdInput) variantIdInput.value = '0';
                        if (buyNowBtn) {
                            buyNowBtn.setAttribute('data-variant-id', '0');
                            buyNowBtn.disabled = true;
                        }
                        if (addBtn) addBtn.disabled = true;
                        if (skuWrapEl) skuWrapEl.classList.add('d-none');
                        if (promptEl) {
                            promptEl.classList.remove('is-selected');
                            const icon = promptEl.querySelector('i');
                            if (icon) icon.className = 'bi bi-sliders2';
                        }
                        if (promptTextEl) {
                            promptTextEl.textContent = state.color && !state.option
                                ? 'Vui lòng chọn tùy chọn cho màu ' + state.color + '.'
                                : (!state.color && state.option
                                    ? 'Vui lòng chọn màu sắc cho tùy chọn ' + state.option + '.'
                                    : 'Vui lòng chọn phân loại sản phẩm trước khi ' + (intent === 'buynow' ? 'mua ngay.' : 'thêm vào giỏ.'));
                        }
                        return;
                    }

                    if (priceEl) priceEl.textContent = Number(match.price).toLocaleString('vi') + '₫';
                    if (origPriceEl) {
                        const showOrig = match.isOnSale === true && match.originalPrice != null;
                        origPriceEl.textContent = showOrig ? Number(match.originalPrice).toLocaleString('vi') + '₫' : '';
                        origPriceEl.classList.toggle('d-none', !showOrig);
                    }
                    if (discountEl) {
                        const disc = Number(match.discountPercentage) || 0;
                        const showDisc = match.isOnSale === true && disc > 0;
                        discountEl.textContent = showDisc ? '-' + disc + '%' : '';
                        discountEl.classList.toggle('d-none', !showDisc);
                    }
                    if (stockBadgeEl) {
                        if (match.stock <= 0) {
                            stockBadgeEl.className = 'badge badge--neutral js-qv-stock-badge';
                            stockBadgeEl.textContent = 'Hết hàng';
                        } else if (match.stock < lowStockThreshold) {
                            stockBadgeEl.className = 'badge badge--warning js-qv-stock-badge';
                            stockBadgeEl.textContent = 'Chỉ còn ' + match.stock;
                        } else {
                            stockBadgeEl.className = 'badge badge--success js-qv-stock-badge';
                            stockBadgeEl.textContent = 'Còn hàng (' + match.stock + ')';
                        }
                    }
                    if (skuEl) skuEl.textContent = match.sku || '—';
                    if (skuWrapEl) skuWrapEl.classList.remove('d-none');

                    if (promptEl) {
                        promptEl.classList.add('is-selected');
                        const icon = promptEl.querySelector('i');
                        if (icon) icon.className = match.stock > 0 ? 'bi bi-check-circle-fill text-success' : 'bi bi-x-circle text-danger';
                    }
                    if (promptTextEl) {
                        promptTextEl.innerHTML = 'Đã chọn: <strong>' + escapeHtml(match.color + ' — ' + match.optionName) + '</strong>';
                    }

                    if (variantIdInput) variantIdInput.value = String(match.id);
                    const available = match.stock > 0;
                    if (addBtn) {
                        addBtn.disabled = !available;
                        const lbl = addBtn.querySelector('span');
                        if (lbl) lbl.textContent = available ? 'Thêm vào giỏ' : 'Hết hàng';
                    }
                    if (buyNowBtn) {
                        buyNowBtn.setAttribute('data-variant-id', String(match.id));
                        buyNowBtn.disabled = !available;
                    }
                }
            });
        }

        if (addForm) {
            addForm.addEventListener('submit', function (e) {
                e.preventDefault();
                const pid = addForm.querySelector('[name="productId"]')?.value;
                const vid = addForm.querySelector('[name="variantId"]')?.value || '0';
                const qty = addForm.querySelector('[name="quantity"]')?.value || '1';
                if (hasVariants && (!vid || Number(vid) <= 0)) {
                    showToast('Vui lòng chọn phân loại sản phẩm trước khi thêm vào giỏ.', 'warning');
                    return;
                }
                if (addBtn) addBtn.disabled = true;
                fetch('/Cart/AddJson', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/x-www-form-urlencoded',
                        'RequestVerificationToken': getCsrfToken(),
                        'X-Requested-With': 'XMLHttpRequest'
                    },
                    body: new URLSearchParams({ productId: pid, quantity: qty, variantId: vid })
                })
                    .then(res => res.json().then(j => ({ ok: res.ok, data: j }), () => ({ ok: false, data: null })))
                    .then(result => {
                        const data = result.data;
                        if (!result.ok || !data || !data.success) {
                            showToast((data && data.message) || 'Không thể thêm vào giỏ', 'error');
                            return;
                        }
                        if (data.cart && typeof data.cart.itemCount !== 'undefined') updateCartBadge(data.cart.itemCount);
                        showToast(data.message || 'Đã thêm vào giỏ hàng.', 'success');
                        if (window.refreshMiniCart) window.refreshMiniCart();
                        if (modalEl) bootstrap.Modal.getOrCreateInstance(modalEl).hide();
                    })
                    .catch(() => showToast('Không thể thêm vào giỏ', 'error'))
                    .finally(() => { if (addBtn) addBtn.disabled = false; });
            });
        }

        if (buyNowBtn) {
            buyNowBtn.addEventListener('click', function () {
                if (buyNowBtn.disabled) return;
                const pid = buyNowBtn.getAttribute('data-product-id');
                const vid = buyNowBtn.getAttribute('data-variant-id') || '0';
                if (hasVariants && (!vid || Number(vid) <= 0)) {
                    showToast('Vui lòng chọn phân loại sản phẩm trước khi mua ngay.', 'warning');
                    return;
                }
                buyNowBtn.disabled = true;
                fetch('/Cart/AddJson', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/x-www-form-urlencoded',
                        'RequestVerificationToken': getCsrfToken(),
                        'X-Requested-With': 'XMLHttpRequest'
                    },
                    body: new URLSearchParams({ productId: pid, quantity: '1', variantId: vid })
                })
                    .then(res => res.json().then(j => ({ ok: res.ok, data: j }), () => ({ ok: false, data: null })))
                    .then(result => {
                        const data = result.data;
                        if (!result.ok || !data || !data.success) {
                            showToast((data && data.message) || 'Không thể mua ngay sản phẩm này', 'error');
                            buyNowBtn.disabled = false;
                            return;
                        }
                        if (data.cart && typeof data.cart.itemCount !== 'undefined') updateCartBadge(data.cart.itemCount);
                        window.location.href = '/Checkout';
                    })
                    .catch(() => {
                        showToast('Không thể mua ngay sản phẩm này', 'error');
                        buyNowBtn.disabled = false;
                    });
            });
        }
    }

    // Safety net: never leave a stuck backdrop / frozen page after the last modal closes
    document.addEventListener('hidden.bs.modal', function () {
        if (document.querySelectorAll('.modal.show').length > 0) return;
        document.querySelectorAll('.modal-backdrop').forEach(b => b.remove());
        document.body.classList.remove('modal-open');
        document.body.style.overflow = '';
        document.body.style.paddingRight = '';
    });
    document.addEventListener('click', function(e) {
        // Quick view trigger (buttons carry data-quickview-url)
        const qvBtn = e.target.closest('[data-quickview-url]');
        if (qvBtn) {
            e.preventDefault();
            openQuickViewModal(qvBtn.dataset.quickviewUrl, 'Xem nhanh sản phẩm');
            return;
        }

        // Compare toggle, globally delegated so it works on cards, quick view, and details.
        const compareBtn = e.target.closest('.js-compare-toggle');
        if (compareBtn) {
            e.preventDefault();
            const pid = compareBtn.dataset.productId;
            if (!pid) return;
            compareBtn.disabled = true;
            fetch('/Compare/ToggleJson', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/x-www-form-urlencoded',
                    'RequestVerificationToken': getCsrfToken(),
                    'X-Requested-With': 'XMLHttpRequest'
                },
                body: new URLSearchParams({ id: pid })
            })
                .then(function (res) {
                    return res.json().then(function (data) { return { ok: res.ok, data: data }; }, function () { return { ok: false, data: null }; });
                })
                .then(function (result) {
                    const data = result.data;
                    syncCompareUI();
                    if (!result.ok || !data) {
                        showToast((data && data.message) || 'Không thể cập nhật danh sách so sánh', 'error');
                        return;
                    }
                    const toastType = data.success ? 'success' : (data.limitReached ? 'warning' : 'error');
                    showToast(data.message || (data.added ? 'Đã thêm vào so sánh!' : 'Đã xóa khỏi so sánh.'), toastType);
                })
                .catch(function () { showToast('Không thể cập nhật danh sách so sánh', 'error'); })
                .finally(function () { compareBtn.disabled = false; });
            return;
        }

        // Wishlist toggle, globally delegated so it works on every product card.
        const wishlistBtn = e.target.closest('.js-wishlist-toggle');
        if (wishlistBtn) {
            e.preventDefault();
            const token = getCsrfToken();
            if (!token) {
                window.location.href = '/Account/Login';
                return;
            }
            const pid = wishlistBtn.dataset.productId;
            wishlistBtn.disabled = true;
            fetch('/Wishlist/ToggleJson', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/x-www-form-urlencoded',
                    'RequestVerificationToken': token,
                    'X-Requested-With': 'XMLHttpRequest'
                },
                body: new URLSearchParams({ productId: pid })
            })
                .then(function (r) { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); })
                .then(function (data) {
                    if (!data.success) {
                        showToast(data.message || 'Không thể cập nhật yêu thích', 'error');
                        return;
                    }
                    wishlistBtn.classList.toggle('active', !!data.added);
                    wishlistBtn.setAttribute('aria-pressed', data.added ? 'true' : 'false');
                    const icon = wishlistBtn.querySelector('i');
                    if (icon) icon.className = 'bi ' + (data.added ? 'bi-heart-fill' : 'bi-heart');
                    // Trang yêu thích: đồng bộ lại danh sách + số đếm + nút "Chuyển tất cả"
                    if (!data.added) {
                        const wishlistPage = document.querySelector('.wishlist-page');
                        const card = wishlistBtn.closest('.product-card');
                        if (wishlistPage && card) {
                            const hadVariants = card.dataset.hasVariants === 'true';
                            card.remove();
                            const remaining = wishlistPage.querySelectorAll('.product-card').length;
                            const sub = wishlistPage.querySelector('.wishlist-actions .page-subtitle');
                            if (sub) sub.textContent = remaining + ' sản phẩm bạn đã lưu.';
                            const moveAll = document.getElementById('btnMoveAll');
                            if (moveAll) {
                                const skipped = parseInt(moveAll.dataset.variantCount || '0', 10) || 0;
                                moveAll.dataset.variantCount = String(Math.max(0, skipped - (hadVariants ? 1 : 0)));
                            }
                            showToast(data.message || 'Đã xóa khỏi yêu thích', 'success');
                            if (remaining === 0) { setTimeout(function () { location.reload(); }, 300); }
                            return;
                        }
                    }
                    showToast(data.message || (data.added ? 'Đã thêm vào yêu thích' : 'Đã xóa khỏi yêu thích'), 'success');
                })
                .catch(function () { showToast('Không thể cập nhật yêu thích', 'error'); })
                .finally(function () { wishlistBtn.disabled = false; });
            return;
        }
    });

    // Buy Now directly from any product card -> require variant picker if product has variants
    document.addEventListener('click', function (e) {
        const buyBtn = e.target.closest('.js-buy-now-btn');
        if (!buyBtn || buyBtn.disabled) return;
        e.preventDefault();
        const pid = buyBtn.getAttribute('data-product-id');
        const vid = buyBtn.getAttribute('data-variant-id') || '0';
        const card = buyBtn.closest('[data-has-variants]');
        const hasVariants = buyBtn.getAttribute('data-has-variants') === 'true'
            || (card && card.getAttribute('data-has-variants') === 'true');
        if (hasVariants && (!vid || Number(vid) <= 0)) {
            openQuickViewModal('/Products/QuickView?id=' + encodeURIComponent(pid) + '&intent=buynow', 'Chọn phân loại để mua ngay');
            return;
        }
        const token = getCsrfToken();
        buyBtn.disabled = true;
        fetch('/Cart/AddJson', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded',
                'RequestVerificationToken': token,
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: new URLSearchParams({ productId: pid, quantity: '1', variantId: vid })
        })
            .then(function (res) { return res.json().then(function (j) { return { ok: res.ok, data: j }; }, function () { return { ok: false, data: null }; }); })
            .then(function (result) {
                const data = result.data;
                if (!result.ok || !data || !data.success) {
                    showToast((data && data.message) || 'Không thể mua ngay sản phẩm này', 'error');
                    buyBtn.disabled = false;
                    return;
                }
                if (data.cart && typeof data.cart.itemCount !== 'undefined') updateCartBadge(data.cart.itemCount);
                window.location.href = '/Checkout';
            })
            .catch(function () {
                showToast('Không thể mua ngay sản phẩm này', 'error');
                buyBtn.disabled = false;
            });
    });

    // Add to cart from any product card, without a full page reload (opens variant picker when needed).
    document.addEventListener('submit', function (e) {
        const form = e.target.closest('.js-add-cart-form');
        if (!form) return;
        e.preventDefault();
        const pid = form.querySelector('[name="productId"]')?.value;
        const qty = form.querySelector('[name="quantity"]')?.value || '1';
        const vid = form.querySelector('[name="variantId"]')?.value || '0';
        const card = form.closest('[data-has-variants]');
        const hasVariants = form.getAttribute('data-has-variants') === 'true'
            || (card && card.getAttribute('data-has-variants') === 'true');
        if (hasVariants && (!vid || Number(vid) <= 0)) {
            openQuickViewModal('/Products/QuickView?id=' + encodeURIComponent(pid) + '&intent=add', 'Chọn phân loại sản phẩm');
            return;
        }
        const token = getCsrfToken();
        const btn = form.querySelector('button[type="submit"]');
        if (btn) btn.disabled = true;
        fetch('/Cart/AddJson', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded',
                'RequestVerificationToken': token,
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: new URLSearchParams({ productId: pid, quantity: qty, variantId: vid })
        })
            .then(function (res) { return res.json().then(function (j) { return { ok: res.ok, data: j }; }, function () { return { ok: false, data: null }; }); })
            .then(function (result) {
                const data = result.data;
                if (!result.ok || !data || !data.success) {
                    showToast((data && data.message) || 'Không thể thêm vào giỏ', 'error');
                    return;
                }
                if (data.cart && typeof data.cart.itemCount !== 'undefined') updateCartBadge(data.cart.itemCount);
                showToast(data.message || 'Đã thêm vào giỏ', 'success');
                if (window.refreshMiniCart) window.refreshMiniCart();
            })
            .catch(function () { showToast('Không thể thêm vào giỏ', 'error'); })
            .finally(function () { if (btn) btn.disabled = false; });
    });

    // ===== TASTESKILL MOTION: Lenis Smooth Scroll, Adaptive Floating Pill, Light-Flood, Tabs & Reveals =====
    (function () {
        if (document.body.classList.contains('admin-body')) return;

        var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        var siteHeader = document.getElementById('siteHeader') || document.querySelector('.site-header');
        var siteFooter = document.querySelector('.site-footer');
        var heroBand = document.querySelector('.home-hero-band');
        var heroFrame = document.getElementById('homeHeroFrame');
        var lfScene = document.getElementById('lfScene');
        var mainNav = document.getElementById('mainNav');
        var searchInput = document.getElementById('liveSearchInput');
        var searchDropdown = document.getElementById('liveSearchDropdown');
        var velTiltEls = Array.prototype.slice.call(document.querySelectorAll('[data-vel-tilt]'));
        var parallaxImgs = Array.prototype.slice.call(document.querySelectorAll('.ts-feature-art img'));
        var featureCards = Array.prototype.slice.call(document.querySelectorAll('#how-it-works .ts-feature[data-fdir]'));
        var benefitCards = Array.prototype.slice.call(document.querySelectorAll('.benefit-card'));
        var footerWord = document.getElementById('footerWord');
        var footerWordWrap = document.getElementById('footerWordWrap');
        var smoothVel = 0;
        var lastY = window.scrollY || 0;
        var currentLfNight = 0;

        // Scroll reveals
        var revealEls = document.querySelectorAll('[data-ts-reveal]');

        // Pointer-tracking glass spotlight on product, bento & Liquid Glass benefit cards (fine pointer only)
        if (!reduceMotion && window.matchMedia && window.matchMedia('(pointer: fine)').matches) {
            document.addEventListener('pointermove', function (e) {
                var card = e.target && e.target.closest ? e.target.closest('.product-card, .deal-card, .bento-hero, .benefit-card') : null;
                if (!card) return;
                var rect = card.getBoundingClientRect();
                card.style.setProperty('--mx', (e.clientX - rect.left).toFixed(0) + 'px');
                card.style.setProperty('--my', (e.clientY - rect.top).toFixed(0) + 'px');
            }, { passive: true });
        }

        // 3D Holographic Interactive Membership Pass (#memCard)
        var memCard = document.getElementById('memCard');
        if (memCard) {
            var memTiers = {
                bronze: { name: 'Hạng Đồng', disc: '0%', pts: '0 – 1.999 điểm', perk: 'Freeship đơn từ 500.000₫' },
                silver: { name: 'Hạng Bạc', disc: '-3%', pts: '2.000 – 9.999 điểm', perk: 'Tối đa 250k · Freeship từ 300k' },
                gold: { name: 'Hạng Vàng', disc: '-5%', pts: 'Từ 10.000 điểm', perk: 'Tối đa 500k · Freeship 0₫ · Ưu tiên bảo hành' }
            };
            if (!reduceMotion && window.matchMedia && window.matchMedia('(pointer: fine)').matches) {
                memCard.addEventListener('pointerenter', function () { memCard.classList.add('is-interacting'); });
                memCard.addEventListener('pointermove', function (e) {
                    var r = memCard.getBoundingClientRect();
                    var px = Math.min(1, Math.max(0, (e.clientX - r.left) / r.width));
                    var py = Math.min(1, Math.max(0, (e.clientY - r.top) / r.height));
                    var rx = ((0.5 - py) * 18).toFixed(2);
                    var ry = ((px - 0.5) * 22).toFixed(2);
                    memCard.style.transform = 'rotateX(' + rx + 'deg) rotateY(' + ry + 'deg) scale(1.02)';
                    memCard.style.setProperty('--gx', (px * 100).toFixed(1) + '%');
                    memCard.style.setProperty('--gy', (py * 100).toFixed(1) + '%');
                    memCard.style.setProperty('--px', px.toFixed(3));
                });
                memCard.addEventListener('pointerleave', function () {
                    memCard.style.transform = '';
                    memCard.classList.remove('is-interacting');
                });
            }
            document.querySelectorAll('.mem-tab').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    var key = btn.getAttribute('data-mem');
                    var t = memTiers[key];
                    if (!t) return;
                    document.querySelectorAll('.mem-tab').forEach(function (b) { b.setAttribute('aria-pressed', 'false'); });
                    btn.setAttribute('aria-pressed', 'true');
                    memCard.setAttribute('data-tier', key);
                    var n = document.getElementById('memTierName');
                    var d = document.getElementById('memTierDisc');
                    var p = document.getElementById('memTierPts');
                    var k = document.getElementById('memTierPerk');
                    if (n) n.textContent = t.name;
                    if (d) d.textContent = t.disc;
                    if (p) p.textContent = t.pts;
                    if (k) k.textContent = t.perk;
                    if (!reduceMotion && typeof memCard.animate === 'function') {
                        memCard.animate(
                            [
                                { transform: 'rotateY(-18deg) scale(0.95)', opacity: 0.85 },
                                { transform: 'rotateY(5deg) scale(1.02)', opacity: 1 },
                                { transform: 'rotateY(0deg) scale(1)', opacity: 1 }
                            ],
                            { duration: 520, easing: 'cubic-bezier(0.16, 1, 0.3, 1)' }
                        );
                    }
                });
            });
        }

        // Footer Giant Wordmark rising characters when scrolled into view
        if (footerWord && footerWordWrap) {
            if (reduceMotion || !('IntersectionObserver' in window)) {
                footerWord.classList.add('is-risen');
            } else {
                var fwIo = new IntersectionObserver(function (entries) {
                    entries.forEach(function (en) {
                        footerWord.classList.toggle('is-risen', en.isIntersecting);
                    });
                }, { threshold: 0.12 });
                fwIo.observe(footerWordWrap);
            }
        }
        if (revealEls.length) {
            if (reduceMotion || !('IntersectionObserver' in window)) {
                revealEls.forEach(function (el) { el.classList.add('is-in'); });
            } else {
                var io = new IntersectionObserver(function (entries) {
                    entries.forEach(function (en) {
                        if (en.isIntersecting) {
                            en.target.classList.add('is-in');
                            io.unobserve(en.target);
                        }
                    });
                }, { threshold: 0.01, rootMargin: '80px 0px 80px 0px' });
                revealEls.forEach(function (el) {
                    var r = el.getBoundingClientRect();
                    if (r.top < window.innerHeight + 80) {
                        el.classList.add('is-in');
                    } else {
                        io.observe(el);
                    }
                });
            }
        }

        // Interactive Hero Showcase Tabs with sliding chip & directional clip wipe
        var tabsWrap = document.getElementById('heroShowcaseTabs');
        if (tabsWrap) {
            var chip = tabsWrap.querySelector('.hero-tabs__chip');
            var tabButtons = Array.prototype.slice.call(tabsWrap.querySelectorAll('.hero-tab'));
            var currentTabIndex = 0;

            function positionChip(btn) {
                if (!chip || !btn) return;
                chip.style.width = btn.offsetWidth + 'px';
                chip.style.transform = 'translateX(' + btn.offsetLeft + 'px)';
            }

            if (tabButtons.length) {
                var initialActive = tabsWrap.querySelector('.hero-tab.is-active') || tabButtons[0];
                positionChip(initialActive);
                window.addEventListener('resize', function () {
                    var activeBtn = tabsWrap.querySelector('.hero-tab.is-active') || tabButtons[0];
                    positionChip(activeBtn);
                });
            }

            tabButtons.forEach(function (btn) {
                btn.addEventListener('click', function () {
                    var nextIndex = parseInt(btn.getAttribute('data-index') || '0', 10);
                    if (nextIndex === currentTabIndex) return;
                    var dir = nextIndex > currentTabIndex ? 1 : -1;
                    currentTabIndex = nextIndex;

                    tabButtons.forEach(function (b) {
                        var isMe = b === btn;
                        b.classList.toggle('is-active', isMe);
                        b.setAttribute('aria-selected', isMe ? 'true' : 'false');
                    });
                    positionChip(btn);

                    var elCode = document.getElementById('heroShowcaseCode');
                    var elMeta = document.getElementById('heroShowcaseMeta');
                    var elStock = document.getElementById('heroShowcaseStock');
                    var elImg = document.getElementById('heroShowcaseImg');
                    var elReadout = document.getElementById('heroShowcaseReadout');
                    var elKicker = document.getElementById('heroShowcaseKicker');
                    var elTitle = document.getElementById('heroShowcaseTitle');
                    var elFeatureLink = document.getElementById('heroShowcaseFeatureLink');
                    var elFeatureLabel = document.getElementById('heroShowcaseFeatureLabel');
                    var elPrice = document.getElementById('heroShowcasePrice');
                    var elOrigPrice = document.getElementById('heroShowcaseOrigPrice');
                    var elDetailsBtn = document.getElementById('heroShowcaseDetailsBtn');

                    var code = btn.getAttribute('data-code') || '';
                    var name = btn.getAttribute('data-name') || '';
                    var brand = btn.getAttribute('data-brand') || '';
                    var category = btn.getAttribute('data-category') || '';
                    var price = btn.getAttribute('data-price') || '';
                    var origPrice = btn.getAttribute('data-orig-price') || '';
                    var imgUrl = btn.getAttribute('data-img') || '';
                    var url = btn.getAttribute('data-url') || '/Products';
                    var stock = btn.getAttribute('data-stock') || '';

                    if (elCode) elCode.textContent = code;
                    if (elMeta) elMeta.textContent = ' — ' + category + ' — ' + brand;
                    if (elStock) elStock.textContent = stock;
                    if (elKicker) elKicker.textContent = 'Sản phẩm nổi bật — ' + brand;
                    if (elTitle) elTitle.textContent = name;
                    if (elFeatureLink) elFeatureLink.setAttribute('href', url);
                    if (elFeatureLabel) elFeatureLabel.textContent = 'Xem chi tiết ' + name;
                    if (elPrice) elPrice.textContent = price;
                    if (elOrigPrice) {
                        elOrigPrice.textContent = origPrice;
                        elOrigPrice.classList.toggle('d-none', !origPrice);
                    }
                    if (elDetailsBtn) elDetailsBtn.setAttribute('href', url);

                    if (elReadout) {
                        try {
                            var specs = JSON.parse(btn.getAttribute('data-specs') || '[]');
                            if (Array.isArray(specs) && specs.length) {
                                elReadout.replaceChildren();
                                specs.forEach(function (item) {
                                    var wrap = document.createElement('div');
                                    wrap.className = 'readout';
                                    var dt = document.createElement('dt');
                                    dt.className = 'k';
                                    dt.textContent = item.k || '';
                                    var dd = document.createElement('dd');
                                    dd.className = 'v';
                                    dd.textContent = item.v || '';
                                    wrap.appendChild(dt);
                                    wrap.appendChild(dd);
                                    elReadout.appendChild(wrap);
                                });
                            }
                        } catch (err) { /* ignore malformed specs JSON */ }
                    }

                    if (elImg && imgUrl) {
                        elImg.src = imgUrl;
                        elImg.alt = name;
                        if (!reduceMotion && typeof elImg.animate === 'function') {
                            var fromClip = dir > 0 ? 'inset(0 0 0 18%)' : 'inset(0 18% 0 0)';
                            elImg.animate(
                                [
                                    { opacity: 0.2, clipPath: fromClip, transform: 'scale(0.96)' },
                                    { opacity: 1, clipPath: 'inset(0 0 0 0)', transform: 'scale(1)' }
                                ],
                                { duration: 420, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' }
                            );
                        }
                    }
                });
            });
        }

        function updateVisualScroll(y, rawVel) {
            // Light-Flood transition progress (3-phase sunrise -> flood -> night curtain)
            if (lfScene && !reduceMotion) {
                var r = lfScene.getBoundingClientRect();
                var span = Math.max(1, lfScene.offsetHeight - window.innerHeight);
                var p = Math.min(1, Math.max(0, -r.top / span));
                var clamp01 = function (v) { return Math.min(1, Math.max(0, v)); };

                // Phase 1: Sun rises & floods the stage in theme accent
                var sunP = clamp01(p / 0.48);
                var sunScale = 0.45 + sunP * 1.45;
                var sunY = (1 - sunP) * 96;
                var sunOp = 0.35 + sunP * 0.65;
                var coreOp = clamp01((p - 0.34) / 0.16);

                // Phase 2: Main commitment copy sharpens out of soft blur
                var keyRevealP = clamp01((p - 0.14) / 0.24);
                var keyBlur = (1 - keyRevealP) * 6;
                var keyScale = 1.05 - keyRevealP * 0.05;

                // Phase 3: Lead kicker fades & drifts upward
                var leadOutP = clamp01((p - 0.48) / 0.14);
                var leadOp = 1 - leadOutP;
                var leadY = -leadOutP * 16;
                var leadScale = 1 - leadOutP * 0.04;

                // Phase 4: Night curtain sweeps down from top & centers main copy
                var nightP = clamp01((p - 0.58) / 0.34);
                var nightY = -105 + nightP * 105;
                var nightOp = nightP > 0 ? 1 : 0;
                var nightGroundOp = clamp01((p - 0.84) / 0.12);
                var grainOp = clamp01((p - 0.12) / 0.25) * 0.16;
                var keyCenterP = clamp01((p - 0.56) / 0.28);
                var keyY = 18 - keyCenterP * 46;

                lfScene.style.setProperty('--lf-sun-scale', sunScale.toFixed(3));
                lfScene.style.setProperty('--lf-sun-y', sunY.toFixed(1) + 'px');
                lfScene.style.setProperty('--lf-sun-op', sunOp.toFixed(3));
                lfScene.style.setProperty('--lf-core-op', coreOp.toFixed(3));
                lfScene.style.setProperty('--lf-night-y', nightY.toFixed(2) + '%');
                lfScene.style.setProperty('--lf-night-op', nightOp.toFixed(0));
                lfScene.style.setProperty('--lf-night-ground-op', nightGroundOp.toFixed(3));
                lfScene.style.setProperty('--lf-grain-op', grainOp.toFixed(3));
                lfScene.style.setProperty('--lf-lead-op', leadOp.toFixed(3));
                lfScene.style.setProperty('--lf-lead-y', leadY.toFixed(1) + 'px');
                lfScene.style.setProperty('--lf-lead-scale', leadScale.toFixed(3));
                lfScene.style.setProperty('--lf-key-op', keyRevealP.toFixed(3));
                lfScene.style.setProperty('--lf-key-blur', keyBlur.toFixed(2) + 'px');
                lfScene.style.setProperty('--lf-key-scale', keyScale.toFixed(3));
                lfScene.style.setProperty('--lf-key-y', keyY.toFixed(1) + 'px');
                lfScene.classList.toggle('is-dark', p > 0.28);
                currentLfNight = nightP;
            }

            // Floating pill adaptive dark/light & auto-tuck
            if (siteHeader) {
                var onDarkHero = heroBand ? (y < heroBand.offsetTop + heroBand.offsetHeight - 210) : false;
                var onDarkFooter = siteFooter ? (siteFooter.getBoundingClientRect().top <= 84) : false;
                var onDarkLf = false;
                if (lfScene) {
                    var lfRect = lfScene.getBoundingClientRect();
                    onDarkLf = lfRect.top <= 84 && lfRect.bottom >= 20 && currentLfNight > 0.35;
                }
                var isDarkSurface = onDarkHero || onDarkFooter || onDarkLf;
                siteHeader.classList.toggle('site-header--on-hero', !!isDarkSurface);
                siteHeader.classList.toggle('site-header--light', !isDarkSurface);

                var delta = y - lastY;
                lastY = y;
                var busy = (mainNav && mainNav.classList.contains('show')) ||
                    (document.activeElement === searchInput) ||
                    (searchDropdown && searchDropdown.classList.contains('show')) ||
                    !!siteHeader.querySelector('.dropdown-menu.show');

                if (busy || y < 140) {
                    siteHeader.dataset.tucked = 'false';
                } else if (delta > 4) {
                    siteHeader.dataset.tucked = 'true';
                } else if (delta < -3) {
                    siteHeader.dataset.tucked = 'false';
                }
            }

            if (!reduceMotion && heroFrame) {
                var hp = Math.min(1, Math.max(0, y / 300));
                var rx = (1 - hp) * 16;
                var sc = 0.91 + hp * 0.09;
                var ty = (1 - hp) * 24;
                heroFrame.style.transform = 'translateY(' + ty.toFixed(1) + 'px) rotateX(' + rx.toFixed(2) + 'deg) scale(' + sc.toFixed(4) + ')';
            }
            if (!reduceMotion && velTiltEls.length) {
                smoothVel += (rawVel - smoothVel) * 0.14;
                var v = Math.max(-28, Math.min(28, smoothVel));
                var skew = (v * 0.03).toFixed(3);
                velTiltEls.forEach(function (el) {
                    el.style.transform = Math.abs(v) > 0.12 ? ('skewY(' + skew + 'deg)') : '';
                });
            }
            if (!reduceMotion && (parallaxImgs.length || featureCards.length || benefitCards.length)) {
                var vh = window.innerHeight;
                parallaxImgs.forEach(function (img) {
                    var r = img.parentElement.getBoundingClientRect();
                    if (r.bottom > -80 && r.top < vh + 80) {
                        var norm = (r.top + r.height * 0.5 - vh * 0.5) / vh;
                        var shift = (norm * -26).toFixed(1);
                        img.style.transform = 'translate3d(0, ' + shift + 'px, 0)';
                    }
                });
                featureCards.forEach(function (card) {
                    var r = card.getBoundingClientRect();
                    var prog = Math.min(1, Math.max(0, (vh * 0.96 - r.top) / (vh * 0.54)));
                    var eased = 1 - Math.pow(1 - prog, 3);
                    var dir = parseFloat(card.getAttribute('data-fdir') || '0');
                    var tx = ((1 - eased) * dir * 72).toFixed(1);
                    var ty = ((1 - eased) * 28).toFixed(1);
                    var sc = (0.94 + eased * 0.06).toFixed(4);
                    card.style.opacity = (0.12 + eased * 0.88).toFixed(3);
                    card.style.transform = 'translate3d(' + tx + 'px, ' + ty + 'px, 0) scale(' + sc + ')';
                });
                benefitCards.forEach(function (card) {
                    var r = card.getBoundingClientRect();
                    var prog = Math.min(1, Math.max(0, (vh * 0.94 - r.top) / (vh * 0.44)));
                    var dir = parseFloat(card.getAttribute('data-bdir') || '0');
                    var tx = ((1 - prog) * dir * 32).toFixed(1);
                    var ty = ((1 - prog) * 24).toFixed(1);
                    card.style.opacity = (0.18 + prog * 0.82).toFixed(3);
                    card.style.transform = 'translate3d(' + tx + 'px, ' + ty + 'px, 0)';
                    card.style.setProperty('--bp', prog.toFixed(3));
                });
            }
        }

        if (!reduceMotion && document.body.classList.contains('page-home') && typeof window.Lenis === 'function') {
            var lenis = new window.Lenis({
                lerp: 0.14,
                wheelMultiplier: 1.0,
                touchMultiplier: 1.0,
                smoothWheel: true
            });
            window.__tnvnLenis = lenis;

            // Pause Lenis while Bootstrap modals or offcanvas drawers are open
            var openOverlayCount = 0;
            function lockLenisScroll(e) {
                if (e && e.defaultPrevented) return;
                openOverlayCount += 1;
                lenis.stop();
            }
            function unlockLenisScroll() {
                openOverlayCount = Math.max(0, openOverlayCount - 1);
                if (openOverlayCount === 0 && !document.querySelector('.modal.show, .offcanvas.show')) {
                    lenis.start();
                }
            }
            document.addEventListener('show.bs.modal', lockLenisScroll);
            document.addEventListener('hidden.bs.modal', unlockLenisScroll);
            document.addEventListener('show.bs.offcanvas', lockLenisScroll);
            document.addEventListener('hidden.bs.offcanvas', unlockLenisScroll);

            function raf(time) {
                lenis.raf(time);
                updateVisualScroll(lenis.scroll, lenis.velocity);
                window.requestAnimationFrame(raf);
            }
            window.requestAnimationFrame(raf);
        } else {
            window.addEventListener('scroll', function () {
                updateVisualScroll(window.scrollY, 0);
            }, { passive: true });
            updateVisualScroll(window.scrollY, 0);
        }
    })();

    // ============================================================
    // SHARED AUTH UX: Show/Hide Password + Live Password Rules
    // ============================================================
    document.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-password-toggle]');
        if (!btn) return;
        var wrap = btn.closest('.password-field');
        var input = wrap ? wrap.querySelector('input') : null;
        if (!input) return;
        var show = input.type === 'password';
        input.type = show ? 'text' : 'password';
        btn.setAttribute('aria-pressed', show ? 'true' : 'false');
        btn.setAttribute('aria-label', show ? 'Ẩn mật khẩu' : 'Hiện mật khẩu');
        btn.setAttribute('title', show ? 'Ẩn mật khẩu' : 'Hiện mật khẩu');
        var icon = btn.querySelector('i');
        if (icon) {
            icon.classList.toggle('bi-eye', !show);
            icon.classList.toggle('bi-eye-slash', show);
        }
        input.focus();
    });

    document.querySelectorAll('[data-pw-rules-for]').forEach(function (list) {
        var targetId = list.getAttribute('data-pw-rules-for');
        var input = targetId ? document.getElementById(targetId) : null;
        if (!input) return;

        var checks = {
            len: function (v) { return v.length >= 6; },
            upper: function (v) { return /[A-Z]/.test(v); },
            lower: function (v) { return /[a-z]/.test(v); },
            digit: function (v) { return /\d/.test(v); },
            special: function (v) { return /[^A-Za-z0-9]/.test(v); }
        };

        function updateRules() {
            var val = input.value || '';
            list.querySelectorAll('[data-pw-rule]').forEach(function (item) {
                var key = item.getAttribute('data-pw-rule');
                var met = val.length > 0 && checks[key] && checks[key](val);
                item.classList.toggle('is-met', !!met);
                var icon = item.querySelector('i');
                if (icon) {
                    icon.classList.toggle('bi-check-circle-fill', !!met);
                    icon.classList.toggle('bi-circle', !met);
                }
            });
        }

        input.addEventListener('input', updateRules);
        updateRules();
    });

    document.querySelectorAll('[data-pw-match-for]').forEach(function (statusEl) {
        var pair = (statusEl.getAttribute('data-pw-match-for') || '').split(':');
        if (pair.length !== 2) return;
        var pw = document.getElementById(pair[0]);
        var confirm = document.getElementById(pair[1]);
        if (!pw || !confirm) return;

        function updateMatch() {
            var cVal = confirm.value || '';
            if (!cVal) {
                statusEl.textContent = '';
                statusEl.className = 'pw-match';
                return;
            }
            if (pw.value === cVal) {
                statusEl.innerHTML = '<i class="bi bi-check-circle-fill" aria-hidden="true"></i> Mật khẩu khớp';
                statusEl.className = 'pw-match is-ok';
            } else {
                statusEl.innerHTML = '<i class="bi bi-exclamation-circle" aria-hidden="true"></i> Mật khẩu xác nhận chưa khớp';
                statusEl.className = 'pw-match is-mismatch';
            }
        }

        pw.addEventListener('input', updateMatch);
        confirm.addEventListener('input', updateMatch);
    });

});

// ===== Phân loại ảnh sản phẩm có nền trắng (JPG/PNG đục) để đóng khung thành photo tile =====
// Ảnh PNG/WebP trong suốt vẫn nổi trực tiếp trên nền màu palette; ảnh nền trắng được đặt
// trên một tile trắng bo góc có chủ đích thay vì lộ hình chữ nhật trắng thô trên nền màu.
(function () {
    var PHOTO_SELECTOR = [
        '.stage-media img',
        '.product-card .product-img-wrapper img',
        '.detail-gallery__main img',
        '.detail-gallery__thumb img',
        '.hp-slide__stage img',
        '.stream-item img',
        '.cmp-stage img',
        '.cmp-suggest__thumb img',
        '.ts-feature-art img',
        '.deal-card__stage img',
        '.bento-hero__stage img',
        '.cart-line__image img',
        '.checkout-summary__thumb img',
        '.live-search-item img',
        '#minicartItemsContainer img',
        '.mini-cart-thumb',
        '.mini-cart-img img'
    ].join(',');
    var canvas = null;
    var ctx = null;
    function classifyPhoto(img) {
        if (!img || img.tagName !== 'IMG' || !img.matches(PHOTO_SELECTOR)) return;
        if (!img.complete || !img.naturalWidth) return;
        var src = img.currentSrc || img.src || '';
        if (!src || src.indexOf('data:') === 0) return;
        if (img.dataset.photoToneSrc === src) return;
        img.dataset.photoToneSrc = src;
        try {
            if (!canvas) {
                canvas = document.createElement('canvas');
                canvas.width = 8;
                canvas.height = 8;
                ctx = canvas.getContext('2d', { willReadFrequently: true });
            }
            ctx.clearRect(0, 0, 8, 8);
            ctx.drawImage(img, 0, 0, 8, 8);
            var data = ctx.getImageData(0, 0, 8, 8).data;
            var borderTotal = 0, borderTransparent = 0, borderWhite = 0;
            for (var y = 0; y < 8; y++) {
                for (var x = 0; x < 8; x++) {
                    if (x > 1 && x < 6 && y > 1 && y < 6) continue;
                    var i = (y * 8 + x) * 4;
                    borderTotal++;
                    var a = data[i + 3];
                    if (a < 24) { borderTransparent++; continue; }
                    var r = data[i], g = data[i + 1], b = data[i + 2];
                    var max = Math.max(r, g, b), min = Math.min(r, g, b);
                    if (a > 200 && min >= 222 && (max - min) <= 22) borderWhite++;
                }
            }
            var isTransparent = borderTransparent >= borderTotal * 0.2;
            var isWhiteBg = borderWhite >= borderTotal * 0.45;
            img.classList.toggle('photo-tile', !isTransparent && isWhiteBg);
        } catch (e) {
            // Không đọc được pixel (hiếm) — bỏ qua, ảnh vẫn hiển thị bình thường.
        }
    }
    function scanPhotos(root) {
        if (!root || !root.querySelectorAll) return;
        if (root.matches && root.matches(PHOTO_SELECTOR)) {
            if (root.complete) classifyPhoto(root);
        }
        root.querySelectorAll(PHOTO_SELECTOR).forEach(function (img) {
            if (img.complete) classifyPhoto(img);
        });
    }
    function bootPhotoScan() {
        scanPhotos(document);
        // Bắt mọi ảnh load xong (lazy-load, đổi src khi chuyển tab sản phẩm, quick view, minicart...)
        document.addEventListener('load', function (e) {
            var target = e.target;
            if (target && target.tagName === 'IMG') classifyPhoto(target);
        }, true);
        var timer = null;
        if (window.MutationObserver) {
            var observer = new MutationObserver(function (mutations) {
                clearTimeout(timer);
                timer = setTimeout(function () {
                    mutations.forEach(function (m) {
                        m.addedNodes.forEach(function (node) {
                            if (node.nodeType === 1) scanPhotos(node);
                        });
                    });
                }, 40);
            });
            observer.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['src'] });
        }
    }
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bootPhotoScan);
    } else {
        bootPhotoScan();
    }
})();

// ===== BLAZOR HYBRID INTEROP =====
window.taingheBlazor = {
    syncCompareCookie: function (ids) {
        var list = Array.isArray(ids)
            ? ids.map(function (id) { return parseInt(id, 10); }).filter(function (id) { return Number.isInteger(id) && id > 0; })
            : [];
        if (list.length === 0) {
            document.cookie = 'CompareProducts=; expires=Thu, 01 Jan 1970 00:00:00 UTC; path=/; SameSite=Lax';
        } else {
            document.cookie = 'CompareProducts=' + encodeURIComponent(JSON.stringify(list)) + '; max-age=604800; path=/; SameSite=Lax';
        }
        if (typeof updateCompareBadge === 'function') updateCompareBadge();
        if (typeof syncCompareButtons === 'function') syncCompareButtons();
        var bar = document.getElementById('stickyCompareBar');
        if (bar && list.length === 0) {
            bar.classList.remove('show', 'visible');
        }
    }
};
