(function () {
    var BURST_KEY = 'tnvn_pt_burst';
    var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    var supportsVT = typeof document.startViewTransition === 'function'
        && !!(window.CSS && CSS.supports && CSS.supports('view-transition-name: none'));

    function clearBurstFlag() {
        try { sessionStorage.removeItem(BURST_KEY); } catch (e) { }
        document.documentElement.removeAttribute('data-vt-burst');
    }

    // Trang đích (/Products): nếu đến từ CTA burst, dựng màn trắng trước khi trình duyệt chụp snapshot mới
    function setupBurstDestination() {
        if (reduceMotion || !supportsVT) {
            clearBurstFlag();
            return;
        }
        var pending = false;
        try {
            pending = sessionStorage.getItem(BURST_KEY) === '1';
            if (pending) sessionStorage.removeItem(BURST_KEY);
        } catch (e) { }
        if (!pending || !document.body) return;
        if (!document.body.classList.contains('page-inner')) return;
        if (!document.querySelector('.catalog-page')) return;

        var curtain = document.createElement('div');
        curtain.className = 'vt-burst-curtain vt-burst-dest';
        curtain.setAttribute('aria-hidden', 'true');
        document.body.appendChild(curtain);

        var revealed = false;
        function reveal() {
            if (revealed) return;
            revealed = true;
            document.documentElement.removeAttribute('data-vt-burst');
            curtain.classList.add('is-opening');
            window.setTimeout(function () {
                if (curtain.parentNode) curtain.parentNode.removeChild(curtain);
            }, 320);
        }

        var bound = false;
        window.addEventListener('pagereveal', function (e) {
            if (e.viewTransition && e.viewTransition.finished && e.viewTransition.finished.finally) {
                bound = true;
                e.viewTransition.finished.finally(reveal);
            }
        });
        window.setTimeout(function () {
            if (!bound) reveal();
        }, 1600);
        window.addEventListener('pageshow', function (e) {
            if (!e.persisted) return;
            clearBurstFlag();
            if (curtain.parentNode) curtain.parentNode.removeChild(curtain);
        });
    }

    // Trang chủ: đánh dấu nút CTA trước khi trình duyệt chụp snapshot cũ (không preventDefault)
    function setupBurstSource() {
        document.addEventListener('click', function (e) {
            if (reduceMotion || !supportsVT) return;
            if (e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
            if (!document.body || !document.body.classList.contains('page-home')) return;
            var cta = e.target && e.target.closest ? e.target.closest('a.btn-hero-neon') : null;
            if (!cta) return;
            if (cta.target && cta.target !== '_self') return;

            cta.classList.add('vt-burst-src');
            document.documentElement.setAttribute('data-vt-burst', '1');
            try { sessionStorage.setItem(BURST_KEY, '1'); } catch (err) { }
        });
        window.addEventListener('pageshow', function () {
            var marks = document.querySelectorAll('.vt-burst-src');
            for (var i = 0; i < marks.length; i++) marks[i].classList.remove('vt-burst-src');
            clearBurstFlag();
        });
    }

    setupBurstDestination();
    setupBurstSource();
})();
