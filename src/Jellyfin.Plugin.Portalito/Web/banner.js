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
            '.ptlBecause{position:relative}',
            '.ptlBecause .emby-scrollbuttons{position:absolute;top:0;right:0;z-index:1;display:flex;align-items:center;justify-content:center;min-height:24px;min-width:104px;padding-top:.85em;color:#fff}',
            '.ptlBecause .emby-scrollbuttons-button>.material-icons{display:block;min-height:24px;min-width:24px}',
            '.ptlBecause .emby-scrollbuttons-button[disabled]{opacity:.3;cursor:default}',
            '@media (hover:none),(pointer:coarse){.ptlBecause .emby-scrollbuttons{display:none}}',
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
    var RETRY_MS = 600000;
    // The "Destacados" titles last asked for: an empty or failed answer isn't asked again before RETRY_MS.
    var featured = { at: 0, empty: false };
    var shownFor = null;

    // Everything shown or kept is one person's: when someone else signs in, it's all dropped.
    function forUser(api) {
        var id = api.getCurrentUserId();
        if (id === shownFor) { return; }
        shownFor = id;
        because = { at: 0, rows: null, loading: false };
        featured = { at: 0, empty: false };
        Array.prototype.forEach.call(document.querySelectorAll('.' + CLASS + ',.ptlBecause'), function (node) { node.parentNode.removeChild(node); });
    }

    // Whether a home section is one of the new titles' rows: by its library's id in its title link, else by its title.
    function isNewRow(section) {
        var ids = (window.ptlHome || {}).newIds || [];
        var link = section.querySelector('.sectionTitleContainer a[href]');
        var href = link ? link.getAttribute('href').replace(/-/g, '') : '';
        if (ids.some(function (id) { return href.indexOf(id) >= 0; })) { return true; }
        var title = section.querySelector('.sectionTitle');
        return !!title && NEW_ROWS.indexOf(title.textContent.trim()) >= 0;
    }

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
        // Not in the TV layout, where the web client's own rows have none either (the remote moves card to card).
        if (!document.documentElement.classList.contains('layout-tv')) { section.appendChild(arrows(scroller)); }
        return section;
    }

    // The arrows the web client's own rows have (its markup and classes, so they look the same), top right of the row:
    // a mouse without a sideways wheel had no way along it. Hidden while everything fits, and on touch screens.
    function arrows(scroller) {
        var box = document.createElement('div');
        box.className = 'emby-scrollbuttons padded-right';
        // Parsed from fixed markup, like the web client's: no data goes in.
        box.innerHTML = ['left', 'right'].map(function (side) {
            return '<button type="button" is="paper-icon-button-light" data-ripple="false" data-direction="' + side
                + '" title="' + (side === 'left' ? 'Anterior' : 'Siguiente') + '" class="emby-scrollbuttons-button paper-icon-button-light">'
                + '<span class="material-icons chevron_' + side + '" aria-hidden="true"></span></button>';
        }).join('');
        var buttons = box.querySelectorAll('button');
        function update() {
            // Cards snap to the row's inner edge, not its outer one: otherwise the first card snaps under the padding and
            // the row starts scrolled (so "previous" would never be off).
            var padding = getComputedStyle(scroller);
            scroller.style.scrollPaddingLeft = padding.paddingLeft;
            scroller.style.scrollPaddingRight = padding.paddingRight;
            var max = scroller.scrollWidth - scroller.clientWidth;
            box.style.visibility = max > 20 ? '' : 'hidden';
            buttons[0].disabled = scroller.scrollLeft <= 1;
            buttons[1].disabled = scroller.scrollLeft >= max - 1;
        }
        Array.prototype.forEach.call(buttons, function (button) {
            button.addEventListener('click', function () {
                var step = Math.max(scroller.clientWidth * 0.8, 200);
                scroller.scrollBy({ left: button.getAttribute('data-direction') === 'left' ? -step : step, behavior: 'smooth' });
            });
        });
        scroller.addEventListener('scroll', update, { passive: true });
        scroller.ptlUpdate = update; // for the one resize handler, which walks the rows on the page
        // Once the cards are laid out (and again when their images change their size).
        requestAnimationFrame(update);
        setTimeout(update, 1500);
        return box;
    }

    window.addEventListener('resize', function () {
        Array.prototype.forEach.call(document.querySelectorAll('.ptlBecause-scroller'), function (scroller) {
            if (scroller.ptlUpdate) { scroller.ptlUpdate(); }
        });
    }, { passive: true });

    function ensureBecause(api, sections) {
        if (sections.querySelector('.ptlBecause')) { return; }
        if (!because.rows || Date.now() - because.at > RETRY_MS) {
            if (!because.loading) {
                because.loading = true;
                var asked = api.getCurrentUserId();
                api.getJSON(api.getUrl('Portalito/BecauseYouWatched/Rows', { userId: asked })).then(function (rows) {
                    if (asked !== shownFor) { return; }
                    because = { at: Date.now(), rows: rows || [], loading: false };
                    schedule();
                }, function () {
                    if (asked === shownFor) { because = { at: Date.now(), rows: [], loading: false }; }
                });
            }
            return;
        }

        var rows = because.rows.filter(function (r) { return r.Items && r.Items.length; });
        var all = sections.querySelectorAll('.verticalSection:not(.ptlBecause)');
        if (!rows.length || all.length < 3) { return; }
        var anchor = null;
        Array.prototype.forEach.call(all, function (section) {
            if (isNewRow(section)) { anchor = section; }
        });
        anchor = anchor || all[1];
        var start = Array.prototype.indexOf.call(all, anchor);
        var last = {};
        rows.forEach(function (row, index) {
            var at = Math.min(start + (index * 6), all.length - 1);
            // Rows that land after the same section follow one another, in their order.
            var after = last[at] || all[at];
            var node = becauseRow(api, row);
            after.parentNode.insertBefore(node, after.nextSibling);
            last[at] = node;
        });
    }

    function ensure() {
        pending = false;
        var sections = document.querySelector('.homePage:not(.hide) .homeSectionsContainer');
        var api = client();
        if (!sections || !api) { return; }
        forUser(api);
        if ((window.ptlHome || {}).because !== false) {
            style();
            ensureBecause(api, sections);
        }

        if (loading || (window.ptlHome || {}).featured === false || sections.parentNode.querySelector('.' + CLASS)) { return; }
        if (featured.empty && Date.now() - featured.at < RETRY_MS) { return; }

        loading = true;
        var asked = api.getCurrentUserId();
        api.getJSON(api.getUrl('Portalito/ForYou', { limit: COUNT, userId: asked })).then(function (result) {
            loading = false;
            var items = ((result && result.Items) || []).filter(function (i) { return i.BackdropImageTags && i.BackdropImageTags.length; });
            if (asked !== shownFor) { return; }
            featured = { at: Date.now(), empty: !items.length };
            if (!items.length || !document.body.contains(sections) || sections.parentNode.querySelector('.' + CLASS)) { return; }
            style();
            sections.parentNode.insertBefore(build(api, items), sections);
        }, function () {
            loading = false;
            featured = { at: Date.now(), empty: true };
        });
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
