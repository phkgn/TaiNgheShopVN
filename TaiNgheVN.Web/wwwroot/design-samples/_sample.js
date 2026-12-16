/* Shared demo interactions for the design-system samples.
   In production these hooks map to the app's real cart/menu code. */
(function () {
    'use strict';

    if (new URLSearchParams(window.location.search).has('clean')) {
        document.body.classList.add('clean');
    }

    // Mobile menu toggles
    document.querySelectorAll('[data-menu-toggle]').forEach(function (button) {
        var id = button.getAttribute('aria-controls');
        var panel = id ? document.getElementById(id) : null;
        if (!panel) return;

        button.addEventListener('click', function () {
            var isOpen = button.getAttribute('aria-expanded') === 'true';
            button.setAttribute('aria-expanded', String(!isOpen));
            panel.hidden = isOpen;
        });
    });

    // Quantity steppers
    document.querySelectorAll('[data-qty]').forEach(function (stepper) {
        var input = stepper.querySelector('input');
        var buttons = stepper.querySelectorAll('button');
        if (!input || buttons.length < 2) return;

        var minus = buttons[0];
        var plus = buttons[1];
        var min = input.min ? Number(input.min) : 1;
        var max = input.max ? Number(input.max) : 99;

        function apply(value) {
            var next = Math.min(max, Math.max(min, value));
            input.value = String(next);
            minus.disabled = next <= min;
            plus.disabled = next >= max;
        }

        minus.addEventListener('click', function () {
            apply((parseInt(input.value, 10) || min) - 1);
        });
        plus.addEventListener('click', function () {
            apply((parseInt(input.value, 10) || min) + 1);
        });
        input.addEventListener('change', function () {
            var parsed = parseInt(input.value, 10);
            apply(Number.isFinite(parsed) ? parsed : min);
        });

        apply(parseInt(input.value, 10) || min);
    });

    // Single-choice option groups (variants, segments)
    document.querySelectorAll('[data-option-group]').forEach(function (group) {
        var options = group.querySelectorAll('[data-option]');
        options.forEach(function (option) {
            option.addEventListener('click', function () {
                options.forEach(function (item) {
                    item.setAttribute('aria-pressed', String(item === option));
                });
            });
        });
    });

    // Toast
    var toastTimer;
    function showToast(message) {
        var toast = document.querySelector('[data-sample-toast]');
        if (!toast) {
            toast = document.createElement('div');
            toast.className = 'sample-toast';
            toast.setAttribute('role', 'status');
            toast.setAttribute('aria-live', 'polite');
            toast.setAttribute('data-sample-toast', '');
            document.body.appendChild(toast);
        }
        toast.textContent = message;
        toast.classList.add('is-visible');
        window.clearTimeout(toastTimer);
        toastTimer = window.setTimeout(function () {
            toast.classList.remove('is-visible');
        }, 2600);
    }

    // Add-to-cart demo (no network call)
    document.querySelectorAll('[data-add-cart]').forEach(function (button) {
        button.addEventListener('click', function () {
            var card = button.closest('[data-product]');
            var name = button.getAttribute('data-product-name') ||
                (card ? card.getAttribute('data-product') : '') || 'Sản phẩm';
            document.querySelectorAll('[data-cart-count]').forEach(function (count) {
                var current = parseInt(count.textContent, 10) || 0;
                count.textContent = String(current + 1);
            });
            showToast('Đã thêm ' + name + ' vào giỏ hàng');
        });
    });

    // "/" focuses the sample search input
    document.addEventListener('keydown', function (event) {
        if (event.key !== '/' || event.ctrlKey || event.metaKey || event.altKey) return;
        var target = event.target;
        var isTyping = target && (
            target.tagName === 'INPUT' ||
            target.tagName === 'TEXTAREA' ||
            target.tagName === 'SELECT' ||
            target.isContentEditable
        );
        if (isTyping) return;
        var search = Array.prototype.slice.call(document.querySelectorAll('[data-search-input]')).filter(function (el) {
            return el.offsetParent !== null;
        })[0];
        if (!search) return;
        event.preventDefault();
        search.focus();
        if (typeof search.select === 'function') search.select();
    });
})();
