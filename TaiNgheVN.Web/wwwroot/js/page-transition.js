(function () {
    var WAVE_KEY = 'tnvn_pt_wave';
    var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    var running = false;

    function clearWaveState() {
        try { sessionStorage.removeItem(WAVE_KEY); } catch (e) { }
        document.documentElement.removeAttribute('data-pt-wave');
        document.documentElement.classList.remove('pt-wave-open');
    }

    function cleanupSource() {
        running = false;
        var layers = document.querySelectorAll('.pt-wave-layer');
        for (var i = 0; i < layers.length; i++) {
            if (layers[i].parentNode) layers[i].parentNode.removeChild(layers[i]);
        }
        var marks = document.querySelectorAll('.pt-wave-press, .pt-wave-hidden');
        for (var j = 0; j < marks.length; j++) {
            marks[j].classList.remove('pt-wave-press', 'pt-wave-hidden');
        }
        clearWaveState();
    }

    // Trang đích (/Products): màn trắng đã phủ từ <head>; mờ dần + nội dung trồi lên
    function setupDestination() {
        if (!document.documentElement.hasAttribute('data-pt-wave')) return;
        try { sessionStorage.removeItem(WAVE_KEY); } catch (e) { }

        window.requestAnimationFrame(function () {
            window.requestAnimationFrame(function () {
                document.documentElement.classList.add('pt-wave-open');
                window.setTimeout(function () {
                    document.documentElement.removeAttribute('data-pt-wave');
                    document.documentElement.classList.remove('pt-wave-open');
                }, 400);
            });
        });
        window.addEventListener('pageshow', function (e) {
            if (!e.persisted) return;
            clearWaveState();
        });
    }

    function playWave(cta, href) {
        running = true;
        var rect = cta.getBoundingClientRect();
        var h = rect.height;
        var cx = rect.left + rect.width / 2;
        var cy = rect.top + rect.height / 2;
        var maxR = Math.hypot(
            Math.max(cx, window.innerWidth - cx),
            Math.max(cy, window.innerHeight - cy)
        ) + 56;
        var targetDiameter = maxR * 2;

        var layer = document.createElement('div');
        layer.className = 'pt-wave-layer';
        layer.setAttribute('aria-hidden', 'true');
        layer.style.setProperty('--pt-cx', cx + 'px');
        layer.style.setProperty('--pt-cy', cy + 'px');

        var veil = document.createElement('span');
        veil.className = 'pt-wave-veil';
        layer.appendChild(veil);

        var bloom = document.createElement('span');
        bloom.className = 'pt-wave-bloom';
        layer.appendChild(bloom);

        for (var i = 1; i <= 5; i++) {
            var ring = document.createElement('span');
            ring.className = 'pt-wave-ring pt-wave-ring-' + i;
            layer.appendChild(ring);
        }

        var disc = document.createElement('span');
        disc.className = 'pt-wave-disc';
        disc.style.left = cx + 'px';
        disc.style.top = cy + 'px';
        disc.style.width = rect.width + 'px';
        disc.style.height = h + 'px';
        disc.style.transition = 'opacity 80ms ease, width 120ms cubic-bezier(0.16, 1, 0.3, 1), height 120ms cubic-bezier(0.16, 1, 0.3, 1), border-radius 120ms ease';
        layer.appendChild(disc);
        document.body.appendChild(layer);

        cta.classList.add('pt-wave-press');

        // 60ms: nút nhún xong → sóng âm bung ra, đĩa trắng thay nút
        window.setTimeout(function () {
            cta.classList.add('pt-wave-hidden');
            disc.style.opacity = '1';
            disc.style.width = (h * 1.04) + 'px';
            disc.style.height = (h * 1.04) + 'px';
            disc.style.borderRadius = '50%';
            layer.classList.add('is-active');
        }, 60);

        // 180ms: vòng tròn trắng + halo mở rộng phủ kín màn hình
        window.setTimeout(function () {
            disc.classList.add('is-expanding');
            disc.style.transition = 'width 240ms cubic-bezier(0.45, 0, 0.22, 1), height 240ms cubic-bezier(0.45, 0, 0.22, 1)';
            disc.style.width = targetDiameter + 'px';
            disc.style.height = targetDiameter + 'px';
        }, 180);

        // 420ms: màn hình đã trắng → điều hướng sang /Products
        window.setTimeout(function () {
            try { sessionStorage.setItem(WAVE_KEY, '1'); } catch (e) { }
            window.location.href = href;
        }, 420);

        // Fallback nếu vì lý do gì đó điều hướng không xảy ra
        window.setTimeout(function () {
            if (running) cleanupSource();
        }, 4000);
    }

    function setupSource() {
        document.addEventListener('click', function (e) {
            if (running || reduceMotion) return;
            if (e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
            if (!document.body || !document.body.classList.contains('page-home')) return;
            var cta = e.target && e.target.closest ? e.target.closest('a.btn-hero-neon') : null;
            if (!cta) return;
            if (cta.target && cta.target !== '_self') return;
            var href = cta.getAttribute('href');
            if (!href || href.charAt(0) === '#') return;

            e.preventDefault();
            playWave(cta, href);
        });
        window.addEventListener('pageshow', cleanupSource);
    }

    setupDestination();
    setupSource();
})();
