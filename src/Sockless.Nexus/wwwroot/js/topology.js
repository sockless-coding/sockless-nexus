// The topology map: shows the way from a device up to the root while it is pointed at or focused. The exposure map: every way
// through a box, to both sides. Zoom and pan are in map.js.
(() => {
  const clear = () => document.querySelectorAll('.map-drawing .on').forEach(e => e.classList.remove('on'));
  const light = line => {
    line.classList.add('on');
    line.parentNode.append(line); // over the lines it shares a part with
  };
  const follow = (drawing, node, from, to) => {
    node.classList.add('on');
    for (const line of drawing.querySelectorAll(`[data-${from}="${node.dataset.node}"]`)) {
      light(line);
      follow(drawing, drawing.querySelector(`[data-node="${line.dataset[to]}"]`), from, to);
    }
  };
  const show = event => {
    const node = event.target.closest?.('.topo-node');
    clear();
    if (!node) return;
    const drawing = node.closest('.map-drawing');
    if (drawing.querySelector('[data-from]')) {
      follow(drawing, node, 'from', 'to');
      follow(drawing, node, 'to', 'from');
      return;
    }
    for (let at = node; at; at = at.dataset.up && drawing.querySelector(`[data-node="${at.dataset.up}"]`)) {
      at.classList.add('on');
      const line = drawing.querySelector(`[data-line="${at.dataset.node}"]`);
      if (line) light(line);
    }
  };
  document.addEventListener('pointerover', show);
  document.addEventListener('focusin', show);
})();
