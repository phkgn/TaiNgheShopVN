(function () {
    var KEY = 'tnvn_pt_wave';
    var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    var supportsVT = typeof document.startViewTransition === 'function'
        && ('onpagereveal' in window)
        && !!(window.CSS && CSS.supports && CSS.supports('view-transition-name: none'));

    function clearWaveState() {
        try { sessionStorage.removeItem(KEY); } catch (e) { }
        var html = document.documentElement;
        html.removeAttribute('data-pt-wave');
        html.classList.remove('pt-wave-open');
        html.style.removeProperty('--pt-origin-x');
        html.style.removeProperty('--pt-origin-y');
        html.style.removeProperty('--pt-origin-r');
    }

    function readOrigin() {
        try {
            var raw = sessionStorage.getItem(KEY);
            if (!raw) return null;
            var origin = JSON.parse(raw);
            var x = Number(origin && origin.x);
            var y = Number(origin && origin.y);
            if (!isFinite(x) || !isFinite(y)) return null;
            return { x: x, y: y };
        } catch (e) { return null; }
    }

    // Trang đích (/Products): tạo ring cho snapshot, đợi View Transition đổ bộ rồi vén màn trắng
    function setupDestination() {
        var html = document.documentElement;
        if (!html.hasAttribute('data-pt-wave')) return;

        var origin = readOrigin();
        try { sessionStorage.removeItem(KEY); } catch (e) { }

        var rings = null;
        if (supportsVT && !reduceMotion && origin) {
            rings = document.createElement('div');
            rings.className = 'pt-wave-rings';
            rings.setAttribute('aria-hidden', 'true');
            for (var i = 1; i <= 5; i++) {
                var ring = document.createElement('span');
                ring.className = 'pt-wave-ring pt-wave-ring-' + i;
                // Tâm vòng sóng trùng tâm nút CTA (box 420px)
                ring.style.left = (origin.x - 210) + 'px';
                ring.style.top = (origin.y - 210) + 'px';
                rings.appendChild(ring);
            }
            document.body.appendChild(rings);
        }

        var revealed = false;
        function cleanupRings() {
            if (rings && rings.parentNode) rings.parentNode.removeChild(rings);
            rings = null;
        }
        function reveal() {
            if (revealed) return;
            revealed = true;
            cleanupRings();
            html.classList.add('pt-wave-open');
            window.setTimeout(function () {
                html.removeAttribute('data-pt-wave');
                html.classList.remove('pt-wave-open');
                html.style.removeProperty('--pt-origin-x');
                html.style.removeProperty('--pt-origin-y');
                html.style.removeProperty('--pt-origin-r');
            }, 440);
        }

        if (!supportsVT || reduceMotion) {
            cleanupRings();
            window.requestAnimationFrame(function () {
                window.requestAnimationFrame(reveal);
            });
        } else {
            var bound = false;
            window.addEventListener('pagereveal', function (e) {
                if (e.viewTransition && e.viewTransition.finished && e.viewTransition.finished.finally) {
                    bound = true;
                    e.viewTransition.finished.finally(reveal);
                }
            });
            // Fallback nếu pagereveal không bắn (tránh kẹt màn trắng)
            window.setTimeout(function () {
                if (!bound) reveal();
            }, 1600);
        }

        window.addEventListener('pageshow', function (e) {
            if (!e.persisted) return;
            cleanupRings();
            clearWaveState();
        });
    }

    // Trang chủ: lưu tâm nút CTA rồi để trình duyệt điều hướng ngay (KHÔNG preventDefault)
    function setupSource() {
        document.addEventListener('click', function (e) {
            if (reduceMotion || !supportsVT) return;
            if (e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
            if (!document.body || !document.body.classList.contains('page-home')) return;
            var cta = e.target && e.target.closest ? e.target.closest('a.btn-hero-neon') : null;
            if (!cta) return;
            if (cta.target && cta.target !== '_self') return;
            var href = cta.getAttribute('href');
            if (!href || (/^\/products\/?$/i.test(href) === false)) return;

            var rect = cta.getBoundingClientRect();
            var origin = {
                x: rect.left + rect.width / 2,
                y: rect.top + rect.height / 2
            };
            try { sessionStorage.setItem(KEY, JSON.stringify(origin)); } catch (err) { }
            document.documentElement.setAttribute('data-pt-wave', '1');
        });
        window.addEventListener('pageshow', function (e) {
            // Chỉ dọn khi trang chủ được restore từ bfcache; không đụng tới trang đích
            if (!e.persisted) return;
            if (!document.body || !document.body.classList.contains('page-home')) return;
            clearWaveState();
        });
    }

    setupDestination();
    setupSource();
})();
