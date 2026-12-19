(function () {
    try {
        if (sessionStorage.getItem('tnvn_pt_burst') === '1') {
            document.documentElement.setAttribute('data-vt-burst', '1');
        }
    } catch (e) { }
})();
