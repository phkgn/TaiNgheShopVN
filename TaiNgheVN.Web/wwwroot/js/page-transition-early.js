(function () {
    try {
        var raw = sessionStorage.getItem('tnvn_pt_wave');
        if (!raw || !/^\/products\/?$/i.test(window.location.pathname)) return;

        var origin = JSON.parse(raw);
        var x = Number(origin && origin.x);
        var y = Number(origin && origin.y);
        if (!isFinite(x) || !isFinite(y)) return;

        var r = Math.hypot(
            Math.max(x, window.innerWidth - x),
            Math.max(y, window.innerHeight - y)
        ) + 48;

        var html = document.documentElement;
        html.setAttribute('data-pt-wave', '1');
        html.style.setProperty('--pt-origin-x', x + 'px');
        html.style.setProperty('--pt-origin-y', y + 'px');
        html.style.setProperty('--pt-origin-r', r + 'px');
    } catch (e) { }
})();
