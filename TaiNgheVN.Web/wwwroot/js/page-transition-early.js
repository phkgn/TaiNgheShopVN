(function () {
    try {
        if (sessionStorage.getItem('tnvn_pt_wave') === '1'
            && /^\/products\/?$/i.test(window.location.pathname)) {
            document.documentElement.setAttribute('data-pt-wave', '1');
        }
    } catch (e) { }
})();
