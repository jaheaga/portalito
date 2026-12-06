/*
 * Portalito: "Destacados", a rotating banner at the top of the web client's home -- each person's first "Para ti" titles
 * with their backdrop, logo and synopsis, like a streaming service's home. Served by the plugin
 * (Portalito/Web/banner.js) and loaded by the web client's index.html, which the plugin adds it to when "FeaturedRow"
 * is on. Reads Portalito/ForYou as the signed-in user. Nothing here changes the server; a failure just leaves no banner.
 */
(function () {
    'use strict';

    var CLASS = 'ptlBanner';
    var COUNT = 6;
    var ROTATE_MS = 8000;
    var pending = false;
    var loading = false;

    function style() {
        if (document.getElementById('ptlBannerStyle')) { return; }
        var css = document.createElement('style');
        css.id = 'ptlBannerStyle';
        css.textContent = [
            '.ptlBanner{position:relative;height:min(58vh,640px);min-height:300px;margin:0 0 1.2em;border-radius:.4em;overflow:hidden;background:#111}',
            '.ptlBanner-slide{position:absolute;inset:0;background-size:cover;background-position:center top;opacity:0;transition:opacity .8s ease}',
            '.ptlBanner-slide.ptlBanner-on{opacity:1}',
            '.ptlBanner-slide:after{content:"";position:absolute;inset:0;background:linear-gradient(90deg,rgba(0,0,0,.85) 0,rgba(0,0,0,.45) 45%,rgba(0,0,0,0) 75%),linear-gradient(0deg,rgba(0,0,0,.7) 0,rgba(0,0,0,0) 40%)}',
            '.ptlBanner-text{position:absolute;left:4%;bottom:12%;width:min(46%,640px);z-index:1;color:#fff}',
            '.ptlBanner-logo{max-width:100%;max-height:9em;margin-bottom:.8em;display:block}',
            '.ptlBanner-title{font-size:2.4em;font-weight:700;margin:0 0 .4em;line-height:1.1}',
            '.ptlBanner-overview{font-size:1.05em;line-height:1.45;margin:0 0 1.2em;display:-webkit-box;-webkit-line-clamp:3;-webkit-box-orient:vertical;overflow:hidden;text-shadow:0 1px 3px #000}',
            '.ptlBanner-more{display:inline-block;padding:.65em 1.6em;border-radius:.3em;background:#fff;color:#000;font-weight:700;text-decoration:none}',
            '.ptlBanner-more:focus,.ptlBanner-more:hover{background:#00a4dc;color:#fff;outline:none}',
            '.ptlBanner-dots{position:absolute;right:3%;bottom:6%;z-index:1;display:flex;gap:.5em}',
            '.ptlBanner-dot{width:.7em;height:.7em;border-radius:50%;border:0;padding:0;background:rgba(255,255,255,.4);cursor:pointer}',
            '.ptlBanner-dot.ptlBanner-on{background:#fff}',
            '.ptlBecause-scroller{display:flex;gap:1.2em;overflow-x:auto;padding-top:.2em;padding-bottom:1em;scroll-snap-type:x proximity;scrollbar-width:none}',
            '.ptlBecause-card{flex:0 0 auto;width:clamp(200px,17.5vw,320px);color:inherit;text-decoration:none;scroll-snap-align:start}',
            '.ptlBecause-img{aspect-ratio:16/9;border-radius:.3em;background:#222 center/cover no-repeat}',
            '.ptlBecause-card:focus .ptlBecause-img,.ptlBecause-card:hover .ptlBecause-img{outline:3px solid #00a4dc}',
            '.ptlBecause-name{margin-top:.5em;font-size:.95em;text-align:center;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}',
            '@media (max-width:50em){.ptlBanner{height:46vh}.ptlBanner-text{width:88%;bottom:14%}.ptlBanner-title{font-size:1.6em}.ptlBanner-overview{-webkit-line-clamp:2}.ptlBanner-logo{max-height:5em}}'
        ].join('\n');
        document.head.appendChild(css);
    }

    function client() {
        var api = window.ApiClient;
        return api && typeof api.getCurrentUserId === 'function' && api.getCurrentUserId() ? api : null;
    }

    function build(api, items) {
        var banner = document.createElement('div');
        banner.className = CLASS;
        banner.setAttribute('role', 'region');
        banner.setAttribute('aria-label', 'Destacados');
        var slides = [], dots = [], text = document.createElement('div'), dotBox = document.createElement('div');
        text.className = 'ptlBanner-text';
        dotBox.className = 'ptlBanner-dots';
        var current = -1, timer = null;

        items.forEach(function (item, index) {
            var slide = document.createElement('div');
            slide.className = 'ptlBanner-slide';
            slide.style.backgroundImage = 'url("' + api.getImageUrl(item.Id, { type: 'Backdrop', maxWidth: 1920, tag: item.BackdropImageTags[0] }) + '")';
            banner.appendChild(slide);
            slides.push(slide);

            var dot = document.createElement('button');
            dot.type = 'button';
            dot.className = 'ptlBanner-dot';
            dot.setAttribute('aria-label', item.Name);
            dot.addEventListener('click', function () { show(index); restart(); });
            dotBox.appendChild(dot);
            dots.push(dot);
        });

        function show(index) {
            if (index === current) { return; }
            current = index;
            var item = items[index];
            slides.forEach(function (s, i) { s.classList.toggle('ptlBanner-on', i === index); });
            dots.forEach(function (d, i) { d.classList.toggle('ptlBanner-on', i === index); });
            text.textContent = '';
            if (item.ImageTags && item.ImageTags.Logo) {
                var logo = document.createElement('img');
                logo.className = 'ptlBanner-logo';
                logo.alt = item.Name;
                logo.src = api.getImageUrl(item.Id, { type: 'Logo', maxWidth: 600, tag: item.ImageTags.Logo });
                text.appendChild(logo);
            } else {
                var title = document.createElement('h2');
                title.className = 'ptlBanner-title';
                title.textContent = item.Name;
                text.appendChild(title);
            }

            if (item.Overview) {
                var overview = document.createElement('p');
                overview.className = 'ptlBanner-overview';
                overview.textContent = item.Overview;
                text.appendChild(overview);
            }

            var more = document.createElement('a');
            more.className = 'ptlBanner-more';
            more.href = '#/details?id=' + encodeURIComponent(item.Id) + (item.ServerId ? '&serverId=' + encodeURIComponent(item.ServerId) : '');
            more.textContent = 'Ver ahora';
            text.appendChild(more);
        }

        function restart() {
            clearInterval(timer);
            if (items.length > 1) {
                timer = setInterval(function () {
                    if (!document.body.contains(banner)) { clearInterval(timer); return; }
                    if (!banner.matches(':hover') && !banner.contains(document.activeElement)) { show((current + 1) % items.length); }
                }, ROTATE_MS);
            }
        }

        banner.appendChild(text);
        if (items.length > 1) { banner.appendChild(dotBox); }
        show(0);
        restart();
        return banner;
    }

    // ---- "Porque viste X" rows, after the new titles' rows ----
    var because = { at: 0, rows: null, loading: false };
    var NEW_ROWS = ['Series nuevas', 'Películas nuevas', 'Anime nuevo'];

    function image(api, item) {
        if (item.ImageTags && item.ImageTags.Thumb) { return api.getImageUrl(item.Id, { type: 'Thumb', maxWidth: 640, tag: item.ImageTags.Thumb }); }
        if (item.BackdropImageTags && item.BackdropImageTags.length) { return api.getImageUrl(item.Id, { type: 'Backdrop', maxWidth: 640, tag: item.BackdropImageTags[0] }); }
        return item.ImageTags && item.ImageTags.Primary ? api.getImageUrl(item.Id, { type: 'Primary', maxWidth: 400, tag: item.ImageTags.Primary }) : '';
    }

    function becauseRow(api, row) {
        var section = document.createElement('div');
        section.className = 'verticalSection ptlBecause';
        var head = document.createElement('div');
        head.className = 'sectionTitleContainer sectionTitleContainer-cards padded-left';
        var title = document.createElement('h2');
        title.className = 'sectionTitle sectionTitle-cards';
        title.textContent = row.Title;
        head.appendChild(title);
        var scroller = document.createElement('div');
        scroller.className = 'ptlBecause-scroller padded-left padded-right';
        row.Items.forEach(function (item) {
            var card = document.createElement('a');
            card.className = 'ptlBecause-card';
            card.href = '#/details?id=' + encodeURIComponent(item.Id) + (item.ServerId ? '&serverId=' + encodeURIComponent(item.ServerId) : '');
            var img = document.createElement('div');
            img.className = 'ptlBecause-img';
            var url = image(api, item);
            if (url) { img.style.backgroundImage = 'url("' + url + '")'; }
            var name = document.createElement('div');
            name.className = 'ptlBecause-name';
            name.textContent = item.Name;
            card.appendChild(img);
            card.appendChild(name);
            scroller.appendChild(card);
        });
        section.appendChild(head);
        section.appendChild(scroller);
        return section;
    }

    function ensureBecause(api, sections) {
        if (sections.querySelector('.ptlBecause')) { return; }
        if (!because.rows || Date.now() - because.at > 600000) {
            if (!because.loading) {
                because.loading = true;
                api.getJSON(api.getUrl('Portalito/BecauseYouWatched/Rows', { userId: api.getCurrentUserId() })).then(function (rows) {
                    because = { at: Date.now(), rows: rows || [], loading: false };
                    schedule();
                }, function () { because = { at: Date.now(), rows: [], loading: false }; });
            }
            return;
        }

        var rows = because.rows.filter(function (r) { return r.Items && r.Items.length; });
        var all = sections.querySelectorAll('.verticalSection:not(.ptlBecause)');
        if (!rows.length || all.length < 3) { return; }
        var anchor = null;
        Array.prototype.forEach.call(all, function (section) {
            var title = section.querySelector('.sectionTitle');
            if (title && NEW_ROWS.indexOf(title.textContent.trim()) >= 0) { anchor = section; }
        });
        anchor = anchor || all[1];
        rows.forEach(function (row, index) {
            var node = becauseRow(api, row);
            var after = index === 0 ? anchor : all[Math.min(Array.prototype.indexOf.call(all, anchor) + (index * 6), all.length - 1)];
            after.parentNode.insertBefore(node, after.nextSibling);
        });
    }

    function ensure() {
        pending = false;
        var sections = document.querySelector('.homePage:not(.hide) .homeSectionsContainer');
        if (sections && client() && (window.ptlHome || {}).because !== false) {
            style();
            ensureBecause(client(), sections);
        }

        if (!sections || loading || (window.ptlHome || {}).featured === false || sections.parentNode.querySelector('.' + CLASS)) { return; }
        var api = client();
        if (!api) { return; }

        loading = true;
        api.getJSON(api.getUrl('Portalito/ForYou', { limit: COUNT, userId: api.getCurrentUserId() })).then(function (result) {
            loading = false;
            var items = ((result && result.Items) || []).filter(function (i) { return i.BackdropImageTags && i.BackdropImageTags.length; });
            if (!items.length || !document.body.contains(sections) || sections.parentNode.querySelector('.' + CLASS)) { return; }
            style();
            sections.parentNode.insertBefore(build(api, items), sections);
        }, function () { loading = false; });
    }

    function schedule() {
        if (!pending) {
            pending = true;
            window.requestAnimationFrame(ensure);
        }
    }

    document.addEventListener('viewshow', schedule);
    new MutationObserver(schedule).observe(document.documentElement, { childList: true, subtree: true });
    schedule();
}());
