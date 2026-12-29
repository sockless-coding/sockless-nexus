// While a page has a part that follows something ([data-live]), the server says when that moved, and the part loads itself again. The
// message itself is empty. Without the connection, the part still asks every ten seconds.
(() => {
  const PAUSE = 500; // a machine at work says something all the time

  const live = () => document.querySelector('#main-content [data-live][hx-trigger*="moved"]');
  let moved = false;
  let timer = 0;

  // A request that is dropped, because another one is on its way, leaves "moved" set. Then this tries again.
  const refresh = () => {
    timer = 0;
    if (!moved || !live()) return;
    htmx.trigger(document.body, 'moved');
    if (moved) later();
  };
  const later = () => { timer ||= setTimeout(refresh, PAUSE); };
  document.addEventListener('htmx:beforeRequest', event => { if (event.detail.elt === live()) moved = false; });

  const connection = new signalR.HubConnectionBuilder().withUrl('/live/software').withAutomaticReconnect().configureLogging(signalR.LogLevel.None).build();
  const move = () => { moved = true; later(); };
  connection.on('moved', move);
  connection.onreconnected(move); // something may have moved in between

  const connect = () => {
    if (live()) {
      if (connection.state === signalR.HubConnectionState.Disconnected) connection.start().then(move, () => {}); // the next answer tries it again
    } else if (connection.state === signalR.HubConnectionState.Connected) connection.stop();
  };

  // The log stays at its end, unless somebody scrolled up to read.
  let read = null;
  const showLog = () => {
    const log = document.getElementById('log');
    if (log) log.scrollTop = read ?? log.scrollHeight;
  };
  document.addEventListener('htmx:beforeSwap', event => {
    const log = document.getElementById('log');
    const isSame = event.detail.requestConfig.elt.matches('[data-live]');
    read = isSame && log && log.scrollHeight - log.scrollTop - log.clientHeight > 8 ? log.scrollTop : null;
  });
  document.addEventListener('htmx:afterSwap', () => { connect(); showLog(); });
  document.addEventListener('htmx:historyRestore', () => { connect(); showLog(); });
  connect();
  showLog();
})();
