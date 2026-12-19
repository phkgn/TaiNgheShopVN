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
            }, 340);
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

    // Trang chủ: cắt nút CTA thành 12 mảnh trước khi trình duyệt chụp snapshot cũ (không preventDefault)
    var SHARD_COLS = 4;
    var SHARD_ROWS = 3;

    function removeShardLayers() {
        var layers = document.querySelectorAll('.vt-shard-layer');
        for (var i = 0; i < layers.length; i++) {
            if (layers[i].parentNode) layers[i].parentNode.removeChild(layers[i]);
        }
    }

    function spawnShards(cta) {
        var rect = cta.getBoundingClientRect();
        if (rect.width < 40 || rect.height < 16) return;

        removeShardLayers();
        var layer = document.createElement('div');
        layer.className = 'vt-shard-layer';
        layer.setAttribute('aria-hidden', 'true');
        var sw = rect.width / SHARD_COLS;
        var sh = rect.height / SHARD_ROWS;

        for (var r = 0; r < SHARD_ROWS; r++) {
            for (var c = 0; c < SHARD_COLS; c++) {
                var idx = r * SHARD_COLS + c + 1;
                var shard = document.createElement('div');
                shard.className = 'vt-shard vt-shard-' + idx;
                shard.style.left = (rect.left + c * sw) + 'px';
                shard.style.top = (rect.top + r * sh) + 'px';
                shard.style.width = sw + 'px';
                shard.style.height = sh + 'px';

                var piece = cta.cloneNode(true);
                piece.removeAttribute('id');
                piece.removeAttribute('href');
                piece.classList.remove('vt-burst-src');
                piece.classList.add('vt-shard-piece');
                piece.style.left = (-c * sw) + 'px';
                piece.style.top = (-r * sh) + 'px';
                piece.style.width = rect.width + 'px';
                piece.style.height = rect.height + 'px';

                shard.appendChild(piece);
                layer.appendChild(shard);
            }
        }
        document.body.appendChild(layer);
    }

    function setupBurstSource() {
        document.addEventListener('click', function (e) {
            if (reduceMotion || !supportsVT) return;
            if (e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
            if (!document.body || !document.body.classList.contains('page-home')) return;
            var cta = e.target && e.target.closest ? e.target.closest('a.btn-hero-neon') : null;
            if (!cta) return;
            if (cta.target && cta.target !== '_self') return;

            cta.classList.add('vt-burst-src');
            spawnShards(cta);
            document.documentElement.setAttribute('data-vt-burst', '1');
            try { sessionStorage.setItem(BURST_KEY, '1'); } catch (err) { }
            // Dọn nếu vì lý do gì đó điều hướng không xảy ra
            window.setTimeout(removeShardLayers, 1500);
        });
        window.addEventListener('pageshow', function () {
            var marks = document.querySelectorAll('.vt-burst-src');
            for (var i = 0; i < marks.length; i++) marks[i].classList.remove('vt-burst-src');
            removeShardLayers();
            clearBurstFlag();
        });
    }

    setupBurstDestination();
    setupBurstSource();
})();
