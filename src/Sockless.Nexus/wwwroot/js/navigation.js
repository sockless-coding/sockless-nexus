// Links and forms inside the shell are loaded by htmx, which replaces only <main>. This keeps the rest of the page right, and
// falls back to a normal page load when the answer doesn't fit the page that is open.
(() => {
  const links = page => [...page.querySelectorAll('.sidebar a')];

  // Differs on the sign-in page, for another user or role, and after an update of Nexus.
  const shell = page => [...page.querySelectorAll('link[rel=stylesheet], script[src]'), ...links(page)]
    .map(e => (e.getAttribute('href') ?? e.getAttribute('src')) + e.textContent).join('\n');

  const parse = html => new DOMParser().parseFromString(html, 'text/html');

  const showSection = page => {
    const next = links(page);
    links(document).forEach((link, i) => {
      const current = next[i].getAttribute('aria-current');
      current ? link.setAttribute('aria-current', current) : link.removeAttribute('aria-current');
    });
    document.querySelector('.topbar').replaceChildren(...page.querySelector('.topbar').childNodes);
  };

  // The server sends a dialog open, for browsers without scripts. The page behind it stays where it was.
  let scrolled = 0;
  const showDialog = () => {
    const main = document.getElementById('main-content');
    const dialog = main?.querySelector('dialog[open]');
    if (!dialog) return false;
    main.scrollTop = scrolled;
    dialog.addEventListener('close', () => main.focus({ preventScroll: true }));
    dialog.removeAttribute('open');
    dialog.showModal();
    return true;
  };

  // As after a normal page load: at the top, and the next Tab goes into the new content.
  const start = () => {
    if (showDialog()) return;
    window.scrollTo(0, 0);
    const main = document.getElementById('main-content');
    main.scrollTop = 0;
    if (!main.contains(document.activeElement) || document.activeElement === main)
      main.focus({ preventScroll: true });
  };

  // A part of a page that is loaded again by itself keeps what somebody opened or closed in it. hx-preserve would do that too, but
  // with the focus inside, the browser then scrolls to it.
  let opened = new Map();
  const rememberOpened = () => { opened = new Map([...document.querySelectorAll('#main-content details[id]')].map(d => [d.id, d.open])); };
  const restoreOpened = () => opened.forEach((open, id) => {
    const details = document.getElementById(id);
    if (details) details.open = open;
  });

  // A part of a page that loads itself again. When that fails it tries again, so nobody has to do anything, and the page stays.
  const isLive = config => config?.elt?.matches?.('[data-live]') ?? false;

  const fail = (message, quiet = false) => {
    const main = document.getElementById('main-content');
    main.querySelector('dialog[open]')?.close(); // it would cover the message
    main.querySelector('.request-error')?.remove();
    const callout = document.createElement('p');
    callout.className = 'callout danger request-error';
    callout.setAttribute('role', 'alert');
    callout.textContent = message;
    main.prepend(callout);
    if (!quiet) callout.scrollIntoView({ block: 'nearest' });
  };

  document.addEventListener('htmx:beforeSwap', event => {
    const { xhr, requestConfig, pathInfo } = event.detail;
    scrolled = document.getElementById('main-content').scrollTop;
    rememberOpened();
    const isGet = requestConfig.verb === 'get';
    if (xhr.status >= 500 && isLive(requestConfig)) {
      waitForNexus();
      return;
    }
    if (xhr.status >= 400) {
      if (isGet) location.assign(xhr.responseURL);
      else fail(`That didn't work (error ${xhr.status}). Reload the page and try again.`);
      return;
    }

    const page = parse(xhr.responseText);
    if (shell(page) === shell(document)) {
      showSection(page);
      return;
    }

    // A page that answers a form directly, such as one with errors in it, can't be loaded again.
    const redirected = xhr.responseURL !== new URL(pathInfo.finalRequestPath, location.href).href;
    if (isGet || redirected || !page.getElementById('main-content')) {
      event.detail.shouldSwap = false;
      location.assign(xhr.responseURL);
    }
  });
  document.addEventListener('htmx:afterSwap', event => {
    if (event.target.id === 'main-content') start();
    else {
      restoreOpened();
      if (isLive(event.detail.requestConfig)) document.querySelector('#main-content .request-error')?.remove();
    }
  });
  const waitForNexus = () => fail("Sockless Nexus doesn't answer right now. It may be restarting. This page goes on by itself.", true);
  document.addEventListener('htmx:sendError', event => isLive(event.detail.requestConfig) ? waitForNexus() : fail("Sockless Nexus can't be reached. Check the connection and try again."));

  // A form that comes back with errors has the same address, and shouldn't need a second press of Back.
  document.addEventListener('htmx:beforeHistoryUpdate', event => {
    const { history } = event.detail;
    if (new URL(history.path, location.href).href === location.href) history.type = 'replace';
  });

  // Back and Forward. Pages are fetched again, because htmx would otherwise keep them in the browser's storage.
  document.addEventListener('htmx:historyCacheMiss', () => htmx.trigger('.shell', 'htmx:abort'));
  document.addEventListener('htmx:historyCacheMissLoad', event => {
    const page = parse(event.detail.response);
    if (shell(page) === shell(document)) {
      showSection(page);
      return;
    }

    event.detail.swapSpec.swapStyle = 'none';
    location.reload();
  });
  document.addEventListener('htmx:historyCacheMissLoadError', () => location.reload());
  document.addEventListener('htmx:historyRestore', start);
  showDialog();
})();
