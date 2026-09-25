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

    // --- 4. LIVE SEARCH ---
    const searchInput = document.getElementById('liveSearchInput');
    const searchDropdown = document.getElementById('liveSearchDropdown');
    let searchTimeout;

    if (searchInput && searchDropdown) {
        searchInput.addEventListener('input', function() {
            clearTimeout(searchTimeout);
            const query = this.value.trim();
            
            if (query.length < 2) {
                searchDropdown.classList.remove('show');
                return;
            }

            searchTimeout = setTimeout(() => {
                // Pseudo AJAX implementation for demonstration 
                // In reality: fetch(`/Products/SearchApi?q=${query}`)
                searchDropdown.innerHTML = '<div class="live-search-empty"><div class="spinner-border spinner-border-sm text-primary"></div> Đang tìm...</div>';
                searchDropdown.classList.add('show');
                
                fetch(`/Products?keyword=${encodeURIComponent(query)}`)
                    .then(res => res.text())
                    .then(html => {
                        // Extract products from the returned HTML or use a real JSON endpoint
                        // For the sake of UI, we simulate a response
                        setTimeout(() => {
                            searchDropdown.innerHTML = `
                                <a href="#" class="live-search-item">
                                    <div class="live-search-info">
                                        <span class="live-search-title">Kết quả tìm kiếm cho: "${query}"</span>
                                        <span class="text-muted" style="font-size:0.75rem;">Nhấn Enter để xem toàn bộ</span>
                                    </div>
                                </a>`;
                        }, 500);
                    }).catch(() => {
                        searchDropdown.innerHTML = '<div class="live-search-empty">Gợi ý tìm kiếm hiển thị ở đây (Cần API hỗ trợ)</div>';
                    });
            }, 500);
        });

        // Hide dropdown on click outside
        document.addEventListener('click', function(e) {
            if (!searchInput.contains(e.target) && !searchDropdown.contains(e.target)) {
                searchDropdown.classList.remove('show');
            }
        });
        
        // Enter to search
        searchInput.addEventListener('keypress', function(e) {
            if(e.key === 'Enter') {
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

    // --- 6. OFFCANVAS CART LOADING ---
    const minicartOffcanvas = document.getElementById('minicartOffcanvas');
    if (minicartOffcanvas) {
        minicartOffcanvas.addEventListener('show.bs.offcanvas', function () {
            const container = document.getElementById('minicartItemsContainer');
            const totalEl = document.getElementById('minicartTotal');
            if (container) {
                container.innerHTML = '<div class="text-center py-5"><div class="spinner-border text-primary" role="status"></div></div>';
            }
            // Reload cart component UI
            fetch('/Cart')
                .then(res => res.text())
                .then(html => {
                    // Extract cart items from /Cart page
                    const parser = new DOMParser();
                    const doc = parser.parseFromString(html, 'text/html');
                    const rows = doc.querySelectorAll('.cart-table tbody tr');
                    
                    if (!rows || rows.length === 0) {
                        if (container) {
                            container.innerHTML = `<div class="text-center py-5 text-muted"><i class="bi bi-cart-x fs-1"></i><p class="mt-2">Giỏ hàng trống</p></div>`;
                        }
                        if (totalEl) totalEl.innerText = '0₫';
                        return;
                    }

                    let injectedHTML = '';
                    let grandTotal = doc.querySelector('.cart-summary .fs-4.fw-bold')?.innerText || '0₫';
                    
                    rows.forEach(row => {
                        const img = row.querySelector('.cart-item-img img')?.src || '';
                        const aTag = row.querySelector('td:nth-child(2) a');
                        const title = aTag ? aTag.innerText.trim() : 'Sản phẩm';
                        const variantTag = row.querySelector('td:nth-child(2) small.text-muted');
                        const variant = variantTag ? variantTag.innerText.trim() : '';
                        const price = row.querySelector('td:nth-child(3)')?.innerText.trim() || '';
                        const qty = row.querySelector('.cart-qty-display')?.innerText.trim() || '1';
                        
                        injectedHTML += `
                            <div class="d-flex mb-3 align-items-center">
                                <img src="${img}" width="60" class="rounded me-3 border" style="object-fit:cover;" />
                                <div class="flex-grow-1">
                                    <h6 class="mb-0 fs-6 text-truncate" style="max-width:180px;">${title}</h6>
                                    <small class="text-muted d-block">${variant}</small>
                                    <div class="fw-bold" style="color:var(--primary);">${price}</div>
                                </div>
                                <div class="text-end ms-2">
                                    <div class="badge bg-secondary mb-1">x${qty}</div>
                                </div>
                            </div>
                        `;
                    });
                    
                    if (container) container.innerHTML = injectedHTML;
                    if (totalEl) totalEl.innerText = grandTotal;
                })
                .catch(() => {
                    if (container) container.innerHTML = '<div class="text-danger text-center mt-3">Lỗi tải giỏ hàng</div>';
                });
        });
    }

    // --- 7. FLY TO CART ANIMATION & QUICK VIEW BINDING ---
    document.addEventListener('click', function(e) {
        // Quick view trigger
        if (e.target.closest('.btn-quick-view')) {
            e.preventDefault();
            const btn = e.target.closest('.btn-quick-view');
            const url = btn.getAttribute('href');
            const modal = new bootstrap.Modal(document.getElementById('quickViewModal'));
            const body = document.getElementById('quickViewModalBody');
            
            body.innerHTML = '<div class="d-flex justify-content-center p-5"><div class="spinner-border text-primary" role="status"></div></div>';
            modal.show();

            fetch(url)
                .then(res => res.text())
                .then(html => {
                    const parser = new DOMParser();
                    const doc = parser.parseFromString(html, 'text/html');
                    const detailCard = doc.querySelector('.detail-card');
                    if (detailCard) {
                        // Transform to Quick view layout
                        body.innerHTML = detailCard.innerHTML;
                        // Minor style cleanup for modal context
                        const imgSec = body.querySelector('.detail-img');
                        if (imgSec) {
                            imgSec.style.minHeight = '300px';
                            imgSec.style.position = 'static';
                        }
                    } else {
                        body.innerHTML = '<div class="p-4 text-center">Không tải được thông tin</div>';
                    }
                });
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