(function () {
    'use strict';

    var token = (new URLSearchParams(location.search).get('t') || '');
    // 没带 t 时不要直接退出：/open 入口会种下 cookie，服务端也认 cookie
    var q = token ? ('&t=' + encodeURIComponent(token)) : '';

    var STYLE = 'width:76px;height:76px;object-fit:cover;border-radius:10px;display:block;margin:6px 0;cursor:zoom-in;background:#222;border:1px solid #333';

    function makeThumb(name) {
        var img = document.createElement('img');
        img.src = '/api/thumb?name=' + encodeURIComponent(name) + '&i=1' + q;
        img.alt = name;
        img.loading = 'lazy';
        img.title = name;
        img.style.cssText = STYLE;
        img.dataset.babepediaAvatar = '1';
        img.onclick = function () { window.open(img.src, '_blank'); };
        img.onerror = function () { img.style.display = 'none'; };
        return img;
    }

    function rows() {
        var r = document.querySelectorAll('tr');
        if (r.length) return r;
        return document.querySelectorAll('[class*="row"], [class*="item"]');
    }

    function inject() {
        var nodes = rows();
        if (!nodes.length) return false;

        var filled = [];
        var done = 0;
        for (var i = 0; i < nodes.length; i++) {
            if (nodes[i].dataset && nodes[i].dataset.babepediaAvatar === '1') done++;
        }
        if (done > 0) return true;

        fetch('/api/state?x=1' + q, { credentials: 'same-origin' })
            .then(function (r) { return r.json(); })
            .then(function (state) {
                var list = (state.mappings || []).filter(function (m) { return m && m.target; });
                if (!list.length) return;

                var nodes = rows();
                for (var i = 0; i < list.length; i++) {
                    var name = list[i].name;
                    if (!name) continue;

                    for (var j = 0; j < nodes.length; j++) {
                        var row = nodes[j];
                        if (row.dataset && row.dataset.babepediaAvatar === '1') continue;
                        if (!row.innerText || row.innerText.indexOf(name) < 0) continue;

                        row.dataset.babepediaAvatar = '1';
                        var cell = row.querySelector('td') || row;
                        cell.appendChild(makeThumb(name));
                        break;
                    }
                }
            })
            .catch(function () { });
        return true;
    }

    // 页面内容多是异步渲染的，先试几轮；表出现后一次性注入
    var tries = 0;
    var timer = setInterval(function () {
        tries++;
        if (inject() || tries > 24) clearInterval(timer);
    }, 400);

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', inject);
    } else {
        inject();
    }

    // 用户手动刷新列表后，给新出现的行补上
    document.addEventListener('click', function (e) {
        var t = e.target;
        if (!t || !t.tagName) return;
        var text = (t.innerText || t.value || '').trim();
        if (text.indexOf('刷新') >= 0 || text.indexOf('重载') >= 0 || text.indexOf('重新载入') >= 0) {
            setTimeout(function () {
                var all = rows();
                for (var i = 0; i < all.length; i++) {
                    if (all[i].dataset) all[i].dataset.babepediaAvatar = '';
                }
                tries = 0;
                inject();
            }, 800);
        }
    }, true);
})();
