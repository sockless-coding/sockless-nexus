// Floor maps: zoom, pan, and moving pins by dragging or with the arrow keys. It only fills in the forms of the page; the server decides.
// The topology map uses the zooming and panning of it.
(() => {
  const steps = [0.1, 0.25, 0.5, 0.75, 1, 1.5, 2, 3, 4, 6];
  const views = {}; // where every map was left, because the page is loaded again after a pin is moved
  let drag = null, keyed = null, moved = false;

  const open = () => document.querySelector('.map');
  const sheetOf = map => map.querySelector('.map-sheet');
  const viewOf = map => views[map.dataset.map] ??= { zoom: 1, left: 0, top: 0 };
  // A floor map fits its frame at first. A drawing has a size of its own, so that its text can be read.
  const resize = (map, zoom) => {
    size(map, zoom);
    map.dispatchEvent(new CustomEvent('map:sized', { bubbles: true })); // pins.js then finds room for the names
  };
  const size = (map, zoom) => {
    const drawing = map.querySelector('.map-drawing'), level = document.querySelector('[data-map-level]');
    if (level) level.textContent = `${Math.round(zoom * 100)}%`;
    if (!drawing) { sheetOf(map).style.width = `${zoom * 100}%`; return; }
    const { width, height } = drawing.viewBox.baseVal;
    drawing.setAttribute('width', width * zoom);
    drawing.setAttribute('height', height * zoom);
  };
  // The zoom at which all of it is in its frame. The frame grows with what is in it, up to its largest height.
  const fit = map => {
    const drawing = map.querySelector('.map-drawing');
    if (!drawing) {
      const picture = map.querySelector('img');
      const tall = map.clientWidth * picture.getAttribute('height') / picture.getAttribute('width');
      return Math.min(1, ((parseFloat(getComputedStyle(map).maxHeight) || Infinity) - map.clientTop * 2) / tall);
    }
    const { width, height } = drawing.viewBox.baseVal, border = map.clientTop * 2;
    const tallest = parseFloat(getComputedStyle(map).maxHeight) || Infinity;
    return Math.min(1, (map.offsetWidth - border) / width, (tallest - border) / height);
  };
  const smallest = map => Math.min(map.querySelector('.map-drawing') ? 0.5 : 1, fit(map));
  const form = () => document.getElementById('pin-move');
  const clamp = value => Math.max(0, Math.min(100, value));
  const round = value => `${Math.round(value * 100) / 100}`;

  const positionAt = (map, x, y) => {
    const box = sheetOf(map).getBoundingClientRect();
    return { x: clamp((x - box.left) / box.width * 100), y: clamp((y - box.top) / box.height * 100) };
  };

  // Keeps what is at a point of the window in its place. Without one: the middle.
  const zoomTo = (map, zoom, point) => {
    const box = map.getBoundingClientRect(), view = viewOf(map), content = map.querySelector('.map-drawing') ?? sheetOf(map);
    const x = point?.x ?? box.left + box.width / 2, y = point?.y ?? box.top + box.height / 2;
    const before = content.getBoundingClientRect(), part = [(x - before.left) / before.width, (y - before.top) / before.height];
    view.zoom = zoom;
    resize(map, zoom);
    const after = content.getBoundingClientRect();
    map.scrollLeft += after.left + part[0] * after.width - x;
    map.scrollTop += after.top + part[1] * after.height - y;
  };
  // Puts a place on the map, in percent, in the middle of the frame.
  const centre = (map, x, y, zoom) => {
    zoomTo(map, zoom);
    const sheet = sheetOf(map).getBoundingClientRect();
    [map.scrollLeft, map.scrollTop] = [x / 100 * sheet.width - map.clientWidth / 2, y / 100 * sheet.height - map.clientHeight / 2];
  };
  const step = (map, direction, point) => {
    const { zoom } = viewOf(map); // between two steps after fitting it
    const next = direction > 0 ? steps.find(s => s > zoom) : Math.max(steps.findLast(s => s < zoom) ?? 0, smallest(map));
    if (next && (next - zoom) * direction > 0) zoomTo(map, next, point);
  };

  const start = () => {
    const map = open();
    if (!map || map.dataset.ready) return;
    map.dataset.ready = 'true';
    const isNew = !views[map.dataset.map], view = viewOf(map);
    resize(map, view.zoom);
    if (isNew && map.dataset.middle) view.left = map.dataset.middle - map.clientWidth / 2;
    [map.scrollLeft, map.scrollTop] = [view.left, view.top];
    const pin = map.querySelector('.pin.selected');
    if (pin) {
      const box = map.getBoundingClientRect(), sheet = sheetOf(map).getBoundingClientRect();
      const x = pin.dataset.x / 100 * sheet.width, y = pin.dataset.y / 100 * sheet.height;
      if (x < map.scrollLeft || x > map.scrollLeft + box.width || y < map.scrollTop || y > map.scrollTop + box.height)
        [map.scrollLeft, map.scrollTop] = [x - box.width / 2, y - box.height / 2];
    }
    // A room fills the frame when it is chosen, and not again after something in it is changed.
    const room = map.querySelector('.room.selected');
    if (room && view.room !== room.dataset.room) {
      const corners = room.querySelector('polygon').getAttribute('points').split(' ').map(c => c.split(',').map(Number));
      const [left, right] = [Math.min(...corners.map(c => c[0])), Math.max(...corners.map(c => c[0]))], [top, bottom] = [Math.min(...corners.map(c => c[1])), Math.max(...corners.map(c => c[1]))];
      const tall = sheetOf(map).getBoundingClientRect().height / view.zoom;
      centre(map, (left + right) / 2, (top + bottom) / 2, Math.max(1, Math.min(steps.at(-1), 85 / (right - left), 0.85 * map.clientHeight / (tall * (bottom - top) / 100))));
      [view.left, view.top] = [map.scrollLeft, map.scrollTop];
    }
    if (!map.classList.contains('drawing')) view.room = room?.dataset.room;
    map.addEventListener('scroll', () => { [view.left, view.top] = [map.scrollLeft, map.scrollTop]; });
    map.addEventListener('wheel', event => {
      if (!event.ctrlKey) return;
      event.preventDefault();
      step(map, event.deltaY < 0 ? 1 : -1, { x: event.clientX, y: event.clientY });
    }, { passive: false });
  };

  const show = (pin, at) => {
    const place = pin.parentElement;
    place.setAttribute('x', `${at.x}%`);
    place.setAttribute('y', `${at.y}%`);
  };
  const back = pin => show(pin, pin.dataset);
  const save = (pin, at) => {
    const fields = form().elements;
    fields.moved.value = pin.dataset.pin;
    fields.x.value = round(at.x);
    fields.y.value = round(at.y);
    form().requestSubmit();
  };

  // A finger scrolls the map. On a phone, the form with the position moves a pin.
  document.addEventListener('pointerdown', event => {
    moved = false;
    const map = event.target.closest('.map');
    if (!map || event.button !== 0 || event.pointerType === 'touch') return;
    const pin = event.target.closest('.pin');
    const box = map.getBoundingClientRect();
    if (!pin && (event.clientX > box.left + map.clientWidth || event.clientY > box.top + map.clientHeight)) return; // a scroll bar
    drag = { map, pin: form() ? pin : null, x: event.clientX, y: event.clientY, left: map.scrollLeft, top: map.scrollTop, at: null };
  });
  document.addEventListener('pointermove', event => {
    if (!drag) return;
    const [dx, dy] = [event.clientX - drag.x, event.clientY - drag.y];
    if (!moved && Math.hypot(dx, dy) < 5) return;
    moved = true;
    if (drag.pin) {
      const box = sheetOf(drag.map).getBoundingClientRect();
      drag.at = { x: clamp(+drag.pin.dataset.x + dx / box.width * 100), y: clamp(+drag.pin.dataset.y + dy / box.height * 100) };
      show(drag.pin, drag.at);
    } else {
      [drag.map.scrollLeft, drag.map.scrollTop] = [drag.left - dx, drag.top - dy];
    }
  });
  document.addEventListener('pointerup', () => {
    if (drag?.at) save(drag.pin, drag.at);
    drag = null;
  });
  document.addEventListener('pointercancel', () => {
    if (drag?.at) back(drag.pin);
    drag = null;
  });
  // From pins.js: a group of pins that was pressed.
  document.addEventListener('map:centre', event => centre(event.target, event.detail.x, event.detail.y, event.detail.zoom));
  document.addEventListener('dragstart', event => { if (event.target.closest?.('.map')) event.preventDefault(); });

  document.addEventListener('click', event => {
    const map = event.target.closest('.map');
    if (map && moved) {
      event.preventDefault(); // the end of a drag is not a click on the link
      event.stopPropagation();
      moved = false;
      return;
    }
    const button = event.target.closest('[data-map-zoom]');
    if (button) {
      const way = button.dataset.mapZoom;
      way === 'fit' ? zoomTo(open(), fit(open())) : +way ? step(open(), +way) : zoomTo(open(), 1);
      return;
    }
    const place = document.getElementById('pin-place');
    if (!map || !place || event.target.closest('.pin, .pin-group, .map-list')) return;
    if (event.target.closest('a')) { event.preventDefault(); event.stopPropagation(); } // a room, which would open
    const at = positionAt(map, event.clientX, event.clientY);
    if (place.elements.inside) place.elements.inside.value = '';
    place.elements.x.value = round(at.x);
    place.elements.y.value = round(at.y);
    map.querySelector('.map-target')?.remove();
    const target = document.createElementNS('http://www.w3.org/2000/svg', 'circle');
    for (const [key, value] of Object.entries({ class: 'map-target', r: 14, cx: `${at.x}%`, cy: `${at.y}%` })) target.setAttribute(key, value);
    map.querySelector('.map-pins').append(target);
  }, true);

  // htmx leaves links in a drawing alone, and loading the whole page would forget the zoom. So a link of its own is pressed instead.
  document.addEventListener('click', event => {
    const link = event.target.closest?.('.map-sheet svg a');
    if (!link || !window.htmx || event.defaultPrevented || event.button || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    const copy = document.createElement('a');
    copy.href = link.getAttribute('href');
    copy.hidden = true;
    link.closest('.map').append(copy);
    window.htmx.process(copy);
    copy.click();
  });

  // Choosing a room to place something in takes back the position.
  document.addEventListener('change', event => {
    if (event.target.id !== 'place-inside' || !event.target.value) return;
    const { x, y } = event.target.form.elements;
    x.value = y.value = '';
    document.querySelector('.map-target')?.remove();
  });

  document.addEventListener('keydown', event => {
    const pin = event.target.closest?.('.pin');
    if (!pin || !form()) return;
    const way = { ArrowUp: [0, -1], ArrowDown: [0, 1], ArrowLeft: [-1, 0], ArrowRight: [1, 0] }[event.key];
    if (way) {
      event.preventDefault();
      if (keyed?.pin !== pin) keyed = { pin, x: +pin.dataset.x, y: +pin.dataset.y };
      const by = event.shiftKey ? 0.2 : 1;
      [keyed.x, keyed.y] = [clamp(keyed.x + way[0] * by), clamp(keyed.y + way[1] * by)];
      show(pin, keyed);
    } else if (event.key === 'Enter' && keyed) {
      event.preventDefault();
      save(pin, keyed);
      keyed = null;
    } else if (event.key === 'Escape' && keyed) {
      back(pin);
      keyed = null;
    }
  });
  document.addEventListener('focusout', event => {
    if (keyed && event.target === keyed.pin) { back(keyed.pin); keyed = null; }
  });

  document.addEventListener('DOMContentLoaded', start);
  document.addEventListener('htmx:afterSettle', start);
  if (document.readyState !== 'loading') start();
})();
