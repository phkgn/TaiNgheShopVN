/* TaiNgheVN service worker: cache app shell tĩnh, network-first cho HTML.
   Chỉ cache tài nguyên tĩnh (css/js/ảnh/font); mọi GET động (JSON, partial,
   /Products/Variants, /Products/QuickView, /Products/SearchSuggest, /Products/RecentlyViewed...)
   luôn đi mạng để không trả dữ liệu cũ. */
const CACHE = 'tainghevn-shell-v15';
const SHELL = [
  '/',
  '/css/site.css',
  '/css/tokens.css',
  '/css/base.css',
  '/css/components.css',
  '/css/storefront.css',
  '/css/admin.css',
  '/css/print.css',
  '/js/site.js',
  '/js/chat.js',
  '/js/vn-location-picker.js',
  '/lib/bootstrap/dist/css/bootstrap.min.css',
  '/lib/bootstrap/dist/js/bootstrap.bundle.min.js',
  '/lib/jquery/dist/jquery.min.js',
  '/favicon.ico',
  '/images/logo-mark.png',
  '/images/logo.png',
  '/icons/icon-192.png'
];
const STATIC_PREFIXES = ['/css/', '/js/', '/lib/', '/fonts/', '/icons/', '/images/', '/user-uploads/'];

self.addEventListener('install', (e) => {
  e.waitUntil(caches.open(CACHE).then((c) => c.addAll(SHELL)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', (e) => {
  e.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (e) => {
  const url = new URL(e.request.url);
  if (e.request.method !== 'GET' || url.origin !== self.location.origin) return;

  // Không bao giờ can thiệp request AJAX/JSON hoặc khu vực động/riêng tư.
  const dynamicPrefixes = ['/Admin', '/api', '/hubs', '/Account', '/Checkout', '/Chat', '/Cart', '/Wishlist', '/Orders', '/Returns', '/Products', '/Compare'];
  const isAjax = e.request.headers.get('X-Requested-With') === 'XMLHttpRequest'
    || (e.request.headers.get('accept') || '').includes('application/json');
  if (isAjax || dynamicPrefixes.some((p) => url.pathname.startsWith(p)) || url.pathname.endsWith('Json')) {
    return;
  }

  // Trang HTML: network-first (dữ liệu luôn tươi)
  if ((e.request.headers.get('accept') || '').includes('text/html')) {
    e.respondWith(fetch(e.request).catch(() => caches.match('/')));
    return;
  }

  // CSS & JS nội bộ: network-first để luôn nhận bản giao diện mới nhất ngay khi F5
  if (url.pathname.startsWith('/css/') || url.pathname.startsWith('/js/')) {
    e.respondWith(
      fetch(e.request)
        .then((res) => {
          if (res && res.ok && res.type === 'basic') {
            const copy = res.clone();
            caches.open(CACHE).then((c) => c.put(e.request, copy));
          }
          return res;
        })
        .catch(() => caches.match(e.request))
    );
    return;
  }

  // Cache-first cho ảnh, font, thư viện bên thứ 3
  const isStatic = STATIC_PREFIXES.some((p) => url.pathname.startsWith(p))
    || url.pathname === '/favicon.ico'
    || url.pathname === '/manifest.webmanifest';
  if (!isStatic) return;

  e.respondWith(
    caches.match(e.request).then(
      (hit) => hit || fetch(e.request).then((res) => {
        if (res && res.ok && res.type === 'basic') {
          const copy = res.clone();
          caches.open(CACHE).then((c) => c.put(e.request, copy));
        }
        return res;
      })
    )
  );
});
