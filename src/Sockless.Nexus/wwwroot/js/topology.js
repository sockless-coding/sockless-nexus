// The topology map: shows the way from a device up to the root while it is pointed at or focused. Zoom and pan are in map.js.
(() => {
  const clear = () => document.querySelectorAll('.map-drawing .on').forEach(e => e.classList.remove('on'));
  const show = event => {
    const node = event.target.closest?.('.topo-node');
    clear();
    if (!node) return;
    const drawing = node.closest('.map-drawing');
    for (let at = node; at; at = at.dataset.up && drawing.querySelector(`[data-node="${at.dataset.up}"]`)) {
      at.classList.add('on');
      const line = drawing.querySelector(`[data-line="${at.dataset.node}"]`);
      if (!line) continue;
      line.classList.add('on');
      line.parentNode.append(line); // over the lines it shares a part with
    }
  };
  document.addEventListener('pointerover', show);
  document.addEventListener('focusin', show);
})();
