/* ==========================================================================
   app.js — 目录滚动高亮 / 移动端抽屉 / 锚点平滑定位
   无第三方依赖
   ========================================================================== */

(function () {
  'use strict';

  var body = document.body;
  var toggle = document.querySelector('[data-nav-toggle]');
  var scrim = document.querySelector('[data-scrim]');
  var sidebar = document.querySelector('[data-sidebar]');

  /* ---------- 移动端目录抽屉 ---------- */
  function closeNav() {
    body.classList.remove('nav-open');
    if (toggle) {
      toggle.setAttribute('aria-expanded', 'false');
    }
  }

  function openNav() {
    body.classList.add('nav-open');
    if (toggle) {
      toggle.setAttribute('aria-expanded', 'true');
    }
  }

  if (toggle) {
    toggle.addEventListener('click', function () {
      if (body.classList.contains('nav-open')) {
        closeNav();
      } else {
        openNav();
      }
    });
  }

  if (scrim) {
    scrim.addEventListener('click', closeNav);
  }

  document.addEventListener('keydown', function (event) {
    if (event.key === 'Escape') {
      closeNav();
    }
  });

  if (sidebar) {
    sidebar.addEventListener('click', function (event) {
      if (event.target.closest('a')) {
        closeNav();
      }
    });
  }

  /* ---------- 目录滚动高亮 ---------- */
  var links = Array.prototype.slice.call(document.querySelectorAll('.toc-link[href^="#"]'));
  if (!links.length || !('IntersectionObserver' in window)) {
    return;
  }

  var linkMap = {};
  var targets = [];

  links.forEach(function (link) {
    var id = decodeURIComponent(link.getAttribute('href').slice(1));
    var target = document.getElementById(id);
    if (target) {
      linkMap[id] = link;
      targets.push(target);
    }
  });

  var visible = {};

  function setActive(id) {
    links.forEach(function (link) {
      var item = link.closest('.toc-item');
      if (item) {
        item.classList.remove('is-active');
      }
    });
    var active = linkMap[id];
    if (active) {
      var item = active.closest('.toc-item');
      if (item) {
        item.classList.add('is-active');
      }
    }
  }

  var observer = new IntersectionObserver(
    function (entries) {
      entries.forEach(function (entry) {
        visible[entry.target.id] = entry.isIntersecting ? entry.intersectionRatio : 0;
      });

      var best = null;
      var bestRatio = 0;
      Object.keys(visible).forEach(function (id) {
        if (visible[id] > bestRatio) {
          bestRatio = visible[id];
          best = id;
        }
      });

      if (best) {
        setActive(best);
      }
    },
    {
      rootMargin: '-72px 0px -55% 0px',
      threshold: [0, 0.25, 0.5, 1]
    }
  );

  targets.forEach(function (target) {
    observer.observe(target);
  });
})();
