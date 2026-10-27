// ===== TaiNgheVN — "Clean Tech" Client-side Scripts =====

// Image preview for file upload inputs
function previewImage(input) {
    const preview = document.getElementById('imagePreview');
    const previewImg = document.getElementById('previewImg');

    if (input.files && input.files[0]) {
        const reader = new FileReader();
        reader.onload = function (e) {
            previewImg.src = e.target.result;
            preview.style.display = 'block';
        };
        reader.readAsDataURL(input.files[0]);
    } else {
        preview.style.display = 'none';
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
            img.style.cssText = 'width:100px;height:100px;object-fit:cover;border-radius:8px;box-shadow:0 2px 8px rgba(0,0,0,.15);';
            container.appendChild(img);
        };
        reader.readAsDataURL(file);
    });
}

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
    document.querySelectorAll('.navbar-custom .nav-link').forEach(function (link) {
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

    // Toast auto-dismiss
    document.querySelectorAll('.toast-notification').forEach(function (t) {
        setTimeout(function () {
            t.style.animation = 'slideInRight .3s ease reverse';
            setTimeout(function () { t.remove(); }, 300);
        }, 5000);
    });
});

// ===== COMPARE BADGE =====
function updateCompareBadge() {
    var count = getCompareCount();
    var badge = document.getElementById('compareBadgeNav');
    if (badge) {
        if (count > 0) {
            badge.textContent = count;
            badge.style.display = 'inline-block';
        } else {
            badge.style.display = 'none';
        }
    }
}

function getCompareCount() {
    var match = document.cookie.match(/(?:^|;\s*)CompareProducts=([^;]*)/);
    if (!match) return 0;
    try {
        var ids = JSON.parse(decodeURIComponent(match[1]));
        return Array.isArray(ids) ? ids.length : 0;
    } catch (_) {
        return 0;
    }
}

// ===== TOAST NOTIFICATIONS =====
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
    toast.innerHTML = '<i class="bi ' + (iconMap[type] || iconMap.info) + '"></i>' +
        '<span>' + message + '</span>' +
        '<button class="toast-close" onclick="this.parentElement.remove()">&times;</button>';
    container.appendChild(toast);

    setTimeout(function () {
        toast.style.animation = 'slideInRight .3s ease reverse';
        setTimeout(function () { toast.remove(); }, 300);
    }, 5000);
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
        window.scrollTo({ top: 0, behavior: 'smooth' });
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

    // --- 3. SCROLL FADE-UP (Intersection Observer) ---
    const fadeElements = document.querySelectorAll('.card, .category-card-v2, .feature-card, .section-title');
    fadeElements.forEach(el => el.classList.add('fade-up-element'));

    const fadeObserver = new IntersectionObserver((entries) => {
        entries.forEach(entry => {
            if (entry.isIntersecting) {
                entry.target.classList.add('visible');
                fadeObserver.unobserve(entry.target);
            }
        });
    }, { rootMargin: '0px 0px -50px 0px', threshold: 0.1 });

    document.querySelectorAll('.fade-up-element').forEach(el => {
        fadeObserver.observe(el);
    });

    // --- 4. LIVE SEARCH (JSON SearchSuggest) ---
    const searchInput = document.getElementById('liveSearchInput');
    const searchDropdown = document.getElementById('liveSearchDropdown');
    let searchTimeout, searchAbort, activeIdx = -1;

    function escapeHtml(s) { return String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])); }

    if (searchInput && searchDropdown) {
        searchInput.addEventListener('input', function() {
            clearTimeout(searchTimeout);
            if (searchAbort) searchAbort.abort();
            const query = this.value.trim();
            activeIdx = -1;
            if (query.length < 2) {
                searchDropdown.classList.remove('show');
                searchDropdown.innerHTML = '';
                return;
            }
            searchTimeout = setTimeout(async () => {
                searchDropdown.innerHTML = '<div class="live-search-empty"><div class="spinner-border spinner-border-sm text-primary"></div> Đang tìm...</div>';
                searchDropdown.classList.add('show');
                searchAbort = new AbortController();
                try {
                    const [res1, res2] = await Promise.all([
                        fetch(`/Products/SearchSuggest?q=${encodeURIComponent(query)}&limit=6`, { signal: searchAbort.signal }),
                        fetch(`/api/suggest?q=${encodeURIComponent(query)}&limit=6`, { signal: searchAbort.signal }).catch(() => null)
                    ]);
                    const items = await res1.json();
                    let semantic = [];
                    try { const j = res2 ? await res2.json() : null; semantic = j?.items ?? []; } catch { semantic = []; }
                    // Merge: ưu tiên exact, bổ sung semantic chưa trùng (có badge ✨)
                    const seen = new Set((items || []).map(p => p.id));
                    const extra = (semantic || []).filter(p => !seen.has(p.id)).slice(0, 3)
                        .map(p => ({ ...p, name: `✨ ${p.name}`, priceFormatted: p.priceFormatted }));
                    const merged = [...(items || []), ...extra];
                    if (!merged || merged.length === 0) {
                        searchDropdown.innerHTML = `<div class="live-search-empty">Không tìm thấy “${escapeHtml(query)}”. Nhấn Enter để tìm nâng cao.</div>`;
                        return;
                    }
                    searchDropdown.innerHTML = merged.map((p, i) => `
                        <a href="${p.url}" class="live-search-item${i === activeIdx ? ' active' : ''}" data-idx="${i}" role="option">
                            ${p.imageUrl ? `<img src="${p.imageUrl}" alt="" width="40" height="40" style="object-fit:cover;border-radius:8px;" />` : `<span class="live-search-noimg"><i class="bi bi-headphones"></i></span>`}
                            <div class="live-search-info">
                                <span class="live-search-title">${escapeHtml(p.name)}</span>
                                <span class="live-search-price">${p.priceFormatted}${p.originalPriceFormatted ? ` <s class="text-muted small">${p.originalPriceFormatted}</s>` : ``}</span>
                            </div>
                        </a>`).join('') + `<a href="/Products?keyword=${encodeURIComponent(query)}" class="live-search-item live-search-all">Xem tất cả kết quả cho “${escapeHtml(query)}” →</a>`;
                } catch (err) {
                    if (err.name !== 'AbortError') searchDropdown.innerHTML = '<div class="live-search-empty">Lỗi tìm kiếm. Nhấn Enter để thử lại.</div>';
                }
            }, 300);
        });

        searchInput.addEventListener('keydown', function(e) {
            const items = searchDropdown.querySelectorAll('.live-search-item[data-idx]');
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

        // Hide dropdown on click outside
        document.addEventListener('click', function(e) {
            if (!searchInput.contains(e.target) && !searchDropdown.contains(e.target)) {
                searchDropdown.classList.remove('show');
            }
        });

        // Enter to search
        searchInput.addEventListener('keypress', function(e) {
            if(e.key === 'Enter' && activeIdx < 0) {
                window.location.href = `/Products?keyword=${encodeURIComponent(this.value.trim())}`;
            }
        });
    }

    // --- 5. STICKY COMPARE BAR ---
    function checkStickyCompare() {
        const compareBar = document.getElementById('stickyCompareBar');
        if (!compareBar) return;
        const count = getCompareCount();
        if (count > 0) {
            compareBar.classList.add('show');
            // Update slots visually
            const slots = document.querySelectorAll('.compare-preview-slot');
            slots.forEach((slot, idx) => {
                if (idx < count) {
                    slot.classList.add('filled');
                    slot.innerHTML = `<i class="bi bi-headphones text-primary"></i><button class="remove-compare-item"><i class="bi bi-x"></i></button>`;
                } else {
                    slot.classList.remove('filled');
                    slot.innerHTML = `<i class="bi bi-plus text-muted"></i>`;
                }
            });
        } else {
            compareBar.classList.remove('show');
        }
    }
    
    // Poll compare cookie or override AddToCompare
    checkStickyCompare();
    const originalShowToast = window.showToast;
    window.showToast = function(msg, type) {
        originalShowToast(msg, type);
        checkStickyCompare(); // Re-check whenever a toast is shown (likely an action occurred)
    };

    if(document.getElementById('btnClearCompare')) {
        document.getElementById('btnClearCompare').addEventListener('click', function() {
            fetch('/Compare/Clear', { method: 'POST' })
                .then(() => {
                    document.cookie = "CompareProducts=; expires=Thu, 01 Jan 1970 00:00:00 UTC; path=/;";
                    checkStickyCompare();
                    updateCompareBadge();
                    showToast('Đã xoá danh sách so sánh', 'success');
                });
        });
    }

    // --- 6. OFFCANVAS CART LOADING (JSON, no HTML parse) ---
    function getCsrfToken() {
        const t = document.querySelector('input[name="__RequestVerificationToken"]');
        return t ? t.value : '';
    }
    async function refreshMiniCart() {
        const container = document.getElementById('minicartItemsContainer');
        const totalEl = document.getElementById('minicartTotal');
        if (!container) return;
        try {
            const res = await fetch('/Cart/MiniCartJson', { headers: { 'X-Requested-With': 'XMLHttpRequest' } });
            const data = await res.json();
            const cart = data.cart || data;
            if (!cart.items || cart.items.length === 0) {
                container.innerHTML = `<div class="text-center py-5 text-muted"><i class="bi bi-cart-x fs-1"></i><p class="mt-2">Giỏ hàng trống</p></div>`;
                if (totalEl) totalEl.innerText = '0₫';
                return;
            }
            container.innerHTML = cart.items.map(it => `
                <div class="d-flex mb-3 align-items-center" data-pid="${it.productId}" data-vid="${it.variantId}">
                    ${it.imageUrl ? `<img src="${it.imageUrl}" width="60" height="60" class="rounded me-3 border" style="object-fit:cover;" alt="" />` : `<div class="rounded me-3 border d-flex align-items-center justify-content-center" style="width:60px;height:60px;background:#F1F5F9;"><i class="bi bi-headphones"></i></div>`}
                    <div class="flex-grow-1">
                        <h6 class="mb-0 fs-6 text-truncate" style="max-width:180px;">${it.productName}</h6>
                        ${it.variantInfo ? `<small class="text-muted d-block">${it.variantInfo}</small>` : ``}
                        <div class="fw-bold" style="color:var(--primary);">${it.unitPriceFormatted}</div>
                        <div class="d-flex align-items-center gap-1 mt-1">
                            <button class="btn btn-sm btn-outline-secondary mini-qty" data-act="dec" aria-label="Giảm">−</button>
                            <span class="mx-1 small fw-bold">x${it.quantity}</span>
                            <button class="btn btn-sm btn-outline-secondary mini-qty" data-act="inc" aria-label="Tăng">+</button>
                            <button class="btn btn-sm btn-link text-danger mini-remove p-0 ms-1" aria-label="Xóa"><i class="bi bi-trash3"></i></button>
                        </div>
                    </div>
                    <div class="text-end ms-2 fw-bold small">${it.subtotalFormatted}</div>
                </div>`).join('');
            if (totalEl) totalEl.innerText = cart.finalTotalFormatted || cart.subtotalFormatted || '0₫';
            bindMiniCartActions();
        } catch {
            container.innerHTML = '<div class="text-danger text-center mt-3">Lỗi tải giỏ hàng</div>';
        }
    }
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
                await fetch('/Cart/RemoveJson', { method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'RequestVerificationToken': getCsrfToken() }, body: new URLSearchParams({ productId: pid, variantId: vid }) });
                delete container.dataset.bound;
                await refreshMiniCart();
                if (window.showToast) showToast('Đã xóa khỏi giỏ.', 'success');
                return;
            }
            const btn = e.target.closest('.mini-qty');
            if (!btn) return;
            qty = btn.dataset.act === 'inc' ? qty + 1 : qty - 1;
            await fetch('/Cart/UpdateQuantityJson', { method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'RequestVerificationToken': getCsrfToken() }, body: new URLSearchParams({ productId: pid, variantId: vid, quantity: qty }) });
            delete container.dataset.bound;
            await refreshMiniCart();
        });
    }
    window.refreshMiniCart = refreshMiniCart;
    const minicartOffcanvas = document.getElementById('minicartOffcanvas');
    if (minicartOffcanvas) {
        minicartOffcanvas.addEventListener('show.bs.offcanvas', function () {
            const container = document.getElementById('minicartItemsContainer');
            if (container) {
                container.innerHTML = '<div class="text-center py-5"><div class="spinner-border text-primary" role="status"></div></div>';
                delete container.dataset.bound;
            }
            refreshMiniCart();
        });
    }

    // --- 7. QUICK VIEW (single global handler, reuse modal instance) ---
    // Safety net: never leave a stuck backdrop / frozen page after modal closes
    document.addEventListener('hidden.bs.modal', function () {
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
            const url = qvBtn.dataset.quickviewUrl;
            const modalEl = document.getElementById('quickViewModal');
            const body = document.getElementById('quickViewModalBody');
            if (!modalEl || !body || !url) {
                if (url) window.location.href = url.replace('/QuickView?id=', '/Details/');
                return;
            }
            body.innerHTML = '<div class="d-flex justify-content-center p-5"><div class="spinner-border text-primary" role="status"></div></div>';
            bootstrap.Modal.getOrCreateInstance(modalEl).show();
            fetch(url)
                .then(res => {
                    if (!res.ok) throw new Error('HTTP ' + res.status);
                    return res.text();
                })
                .then(html => { body.innerHTML = html; })
                .catch(() => { body.innerHTML = '<div class="p-4 text-center text-danger">Không tải được. <a href="' + url.replace('/QuickView?id=', '/Details/') + '">Mở trang chi tiết</a></div>'; });
            return;
        }

        // Add to cart fly animation
        const formAddToCart = e.target.closest('form[action="/Cart/Add"]');
        if (formAddToCart && e.target.closest('button[type="submit"]')) {
            const btn = e.target.closest('button[type="submit"]');
            
            // Find closest product image
            let productImg = null;
            const detailCard = btn.closest('.detail-card');
            const prodCard = btn.closest('.product-card');
            const modalBody = btn.closest('.modal-body');

            if (detailCard) productImg = detailCard.querySelector('.gallery-main img');
            else if (prodCard) productImg = prodCard.querySelector('.product-img-front');
            else if (modalBody) productImg = modalBody.querySelector('img');

            if (productImg) {
                const imgClone = productImg.cloneNode();
                const rect = productImg.getBoundingClientRect();
                const cartNav = document.getElementById('cartNavLink').getBoundingClientRect();

                imgClone.className = 'flying-img';
                imgClone.style.top = rect.top + 'px';
                imgClone.style.left = rect.left + 'px';
                imgClone.style.width = '80px';
                imgClone.style.height = '80px';
                document.body.appendChild(imgClone);

                setTimeout(() => {
                    imgClone.style.top = cartNav.top + 'px';
                    imgClone.style.left = cartNav.left + 'px';
                    imgClone.style.width = '20px';
                    imgClone.style.height = '20px';
                    imgClone.style.opacity = '0';
                    imgClone.style.transform = 'scale(0.5)';
                }, 50);

                setTimeout(() => {
                    imgClone.remove();
                    // Optional: bounce the cart icon
                    document.getElementById('cartNavLink').style.animation = 'heartPulse 0.4s ease';
                    setTimeout(() => document.getElementById('cartNavLink').style.animation = '', 400);
                }, 850);
            }
        }
    });

});