// Drawing the outline of a room. The text field has the corners, and this only fills it in; the server decides.
(() => {
  const near = 8; // pixels
  let drag = null;
  const field = () => document.querySelector('[data-room-corners]');
  const map = () => document.querySelector('.map.drawing');
  const clamp = value => Math.max(0, Math.min(100, value));
  const round = value => Math.round(value * 100) / 100;
  const draw = (name, attributes) => {
    const element = document.createElementNS('http://www.w3.org/2000/svg', name);
    for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, value);
    return element;
  };

  const read = () => field().value.split('\n').map(line => line.trim().split(/[\s,]+/).map(Number)).filter(c => c.length === 2 && c.every(n => n >= 0 && n <= 100)).map(([x, y]) => ({ x, y }));
  const write = corners => { field().value = corners.map(c => `${round(c.x)} ${round(c.y)}`).join('\n'); };

  // Changes what is there where it can, because the corner that is dragged or has the focus must stay the same element.
  const show = corners => {
    const layer = map().querySelector('.map-pins');
    let draft = layer.querySelector('.room-draft');
    if (!draft) {
      const box = draw('svg', { viewBox: '0 0 100 100', preserveAspectRatio: 'none', width: '100%', height: '100%' });
      draft = draw('polygon', { class: 'room-draft' });
      box.append(draft);
      layer.append(box);
    }
    draft.setAttribute('points', corners.map(c => `${c.x},${c.y}`).join(' '));
    const handles = [...layer.querySelectorAll('.room-corner')];
    handles.slice(corners.length).forEach(handle => handle.parentElement.remove());
    corners.forEach((corner, i) => {
      let handle = handles[i];
      if (!handle) {
        const place = draw('svg', {});
        handle = draw('g', { class: 'room-corner', role: 'button', tabindex: 0 });
        handle.append(draw('rect', { x: -12, y: -12, width: 24, height: 24, 'fill-opacity': 0, 'stroke-opacity': 0 }), draw('rect', { x: -6, y: -6, width: 12, height: 12 }));
        place.append(handle);
        layer.append(place);
      }
      handle.dataset.corner = i;
      handle.setAttribute('aria-label', `Corner ${i + 1}: ${round(corner.x)}% from the left, ${round(corner.y)}% from the top`);
      handle.parentElement.setAttribute('x', `${corner.x}%`);
      handle.parentElement.setAttribute('y', `${corner.y}%`);
    });
  };
  const change = corners => { write(corners); show(corners); };

  const sheet = () => map().querySelector('.map-sheet').getBoundingClientRect();
  // In line with other corners, of this room and of the others, so that walls are straight and rooms meet.
  const at = (event, corners, except) => {
    const box = sheet(), point = { x: clamp((event.clientX - box.left) / box.width * 100), y: clamp((event.clientY - box.top) / box.height * 100) };
    if (event.altKey) return point;
    const others = [...map().querySelectorAll('.room polygon')].flatMap(p => p.getAttribute('points').split(' ').map(c => { const [x, y] = c.split(',').map(Number); return { x, y }; }));
    const all = [...others, ...corners.filter((_, i) => i !== except)];
    const line = (key, size) => all.map(c => c[key]).filter(v => Math.abs(v - point[key]) * size / 100 < near).sort((a, b) => Math.abs(a - point[key]) - Math.abs(b - point[key]))[0] ?? point[key];
    return { x: line('x', box.width), y: line('y', box.height) };
  };
  // The side that was pressed, so that the new corner goes in it. Otherwise it goes at the end.
  const sideAt = (event, corners) => {
    if (corners.length < 3) return corners.length;
    const box = sheet(), pixels = corners.map(c => [box.left + c.x * box.width / 100, box.top + c.y * box.height / 100]);
    const found = pixels.findIndex(([ax, ay], i) => {
      const [bx, by] = pixels[(i + 1) % pixels.length], [dx, dy] = [bx - ax, by - ay];
      const along = Math.max(0, Math.min(1, ((event.clientX - ax) * dx + (event.clientY - ay) * dy) / (dx * dx + dy * dy || 1)));
      return Math.hypot(event.clientX - ax - along * dx, event.clientY - ay - along * dy) < near;
    });
    return found < 0 ? corners.length : found + 1;
  };

  // Before map.js sees it, which would move the map.
  document.addEventListener('pointerdown', event => {
    const handle = map() && event.target.closest?.('.room-corner');
    if (!handle || event.button !== 0) return;
    event.stopPropagation();
    drag = { index: +handle.dataset.corner, x: event.clientX, y: event.clientY, moved: false };
    handle.setPointerCapture(event.pointerId);
  }, true);
  document.addEventListener('pointermove', event => {
    if (!drag || (!drag.moved && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 3)) return;
    drag.moved = true;
    const corners = read();
    corners[drag.index] = at(event, corners, drag.index);
    change(corners);
  });
  for (const end of ['pointerup', 'pointercancel']) document.addEventListener(end, () => { drag = null; });

  document.addEventListener('click', event => {
    if (!map()) return;
    if (event.target.closest('[data-room-clear]')) { change([]); return; }
    if (!event.target.closest('.map.drawing') || event.target.closest('.room-corner')) return;
    const corners = read();
    corners.splice(sideAt(event, corners), 0, at(event, corners));
    change(corners);
  });
  document.addEventListener('keydown', event => {
    const handle = map() && event.target.closest?.('.room-corner');
    if (!handle) return;
    const corners = read(), index = +handle.dataset.corner;
    const way = { ArrowUp: [0, -1], ArrowDown: [0, 1], ArrowLeft: [-1, 0], ArrowRight: [1, 0] }[event.key];
    if (way) {
      const by = event.shiftKey ? 0.2 : 1;
      corners[index] = { x: clamp(corners[index].x + way[0] * by), y: clamp(corners[index].y + way[1] * by) };
    } else if (event.key === 'Delete' || event.key === 'Backspace') corners.splice(index, 1);
    else return;
    event.preventDefault();
    change(corners);
    if (!way) (map().querySelectorAll('.room-corner')[Math.min(index, corners.length - 1)] ?? map()).focus({ preventScroll: true });
  });
  document.addEventListener('input', event => { if (event.target === field() && map()) show(read()); });

  const start = () => { if (map() && field()) show(read()); };
  document.addEventListener('DOMContentLoaded', start);
  document.addEventListener('htmx:afterSettle', start);
  if (document.readyState !== 'loading') start();
})();
