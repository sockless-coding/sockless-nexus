// Moving things in a rack by dragging or with the arrow keys. It only fills in the form of the page; the server decides.
(() => {
  const unitHeight = 24, side = 25, wide = 246, inner = 450, step = 15; // the last two in millimetres
  let drag = null, keyed = null, moved = false;

  const form = () => document.getElementById('rack-move');
  const read = item => {
    const view = item.closest('.rack-view');
    return { item, id: item.dataset.item, unit: +item.dataset.unit, height: +item.dataset.height, half: item.dataset.half === 'true',
      left: +item.dataset.left, width: +item.dataset.width, on: item.dataset.on, shelf: item.dataset.shelf === 'true', view };
  };

  // What stands on it comes along, and a shelf shares its units with what stands on it.
  const isTaken = (thing, view, unit, left) => {
    const all = [...document.querySelectorAll('a.rack-item[data-item]')].map(read), moving = new Set([thing.id]);
    for (let size = 0; size !== moving.size;) {
      size = moving.size;
      all.filter(other => moving.has(other.on)).forEach(other => moving.add(other.id));
    }
    const bottom = (item, at) => rowOf(item, view, at) + item.height;
    return all.some(other => !moving.has(other.id) && other.unit <= unit + thing.height - 1 && unit <= other.unit + other.height - 1
      && left < other.left + other.width && other.left < left + thing.width
      && (other.view.dataset.face === view.dataset.face || !other.half || !thing.half)
      && !(other.id === thing.on && other.shelf && bottom(thing, unit) <= bottom(other, other.unit)));
  };

  // Millimetres are always from the left as seen from the front, so the rear is mirrored.
  const mirror = (thing, view, left) => view.dataset.face === 'Front' ? left : inner - left - thing.width;
  const within = (thing, left) => Math.max(0, Math.min(left, inner - thing.width));
  const clamp = (thing, view, unit) => Math.max(1, Math.min(unit, +view.dataset.units - thing.height + 1));
  const rowOf = (thing, view, unit) => view.dataset.fromTop === 'true' ? unit - 1 : +view.dataset.units - (unit + thing.height - 1);
  const unitAt = (thing, view, row) => clamp(thing, view, view.dataset.fromTop === 'true' ? row + 1 : +view.dataset.units - row - thing.height + 1);

  const clear = () => document.querySelectorAll('.rack-target').forEach(e => e.remove());
  const show = (thing, view, unit, left) => {
    clear();
    const taken = isTaken(thing, view, unit, left), y = rowOf(thing, view, unit) * unitHeight + 2, height = thing.height * unitHeight - 2;
    const x = side + Math.round(mirror(thing, view, left) * wide / inner), width = Math.round(thing.width * wide / inner);
    const make = (name, values) => {
      const element = document.createElementNS('http://www.w3.org/2000/svg', name);
      for (const [key, value] of Object.entries(values)) element.setAttribute(key, value);
      return element;
    };
    const target = make('g', { class: taken ? 'rack-target taken' : 'rack-target' });
    const word = make('text', { x: x + width / 2, y: y + height / 2 + 5, 'text-anchor': 'middle' });
    word.textContent = taken ? 'taken' : `${unit}`;
    target.append(make('rect', { x, y, width, height }), word);
    view.append(target);
    return { view, unit, left, taken };
  };

  const save = (thing, place) => {
    clear();
    if (place.taken || (place.unit === thing.unit && place.left === thing.left && place.view === thing.view)) return;
    const fields = form().elements;
    fields.mounted.value = thing.id;
    fields.unit.value = place.unit;
    fields.left.value = place.left;
    fields.face.value = place.view.dataset.face;
    form().requestSubmit();
  };

  // A finger scrolls the page. On a phone, the form of the item does the same.
  document.addEventListener('pointerdown', event => {
    moved = false;
    const item = event.target.closest('a.rack-item[data-item]');
    if (!item || !form() || event.button !== 0 || event.pointerType === 'touch') return;
    const thing = read(item);
    const row = Math.floor((event.clientY - thing.view.getBoundingClientRect().top) / unitHeight);
    drag = { ...thing, x: event.clientX, y: event.clientY, grip: row - rowOf(thing, thing.view, thing.unit), place: null };
  });
  document.addEventListener('pointermove', event => {
    if (!drag) return;
    if (!drag.place && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 5) return;
    moved = true;
    const view = document.elementFromPoint(event.clientX, event.clientY)?.closest('.rack-view') ?? drag.place?.view ?? drag.view;
    const row = Math.floor((event.clientY - view.getBoundingClientRect().top) / unitHeight) - drag.grip;
    const across = mirror(drag, drag.view, drag.left) + Math.round((event.clientX - drag.x - view.getBoundingClientRect().left + drag.view.getBoundingClientRect().left) * inner / wide / step) * step;
    drag.place = show(drag, view, unitAt(drag, view, row), mirror(drag, view, within(drag, across)));
  });
  document.addEventListener('pointerup', () => {
    if (drag?.place) save(drag, drag.place);
    drag = null;
  });
  document.addEventListener('pointercancel', () => { drag = null; clear(); });
  document.addEventListener('dragstart', event => { if (event.target.closest?.('.rack-view')) event.preventDefault(); });
  document.addEventListener('click', event => {
    if (moved && event.target.closest('.rack-view')) event.preventDefault(); // the end of a drag is not a click on the link
    moved = false;
  }, true);

  document.addEventListener('keydown', event => {
    const item = event.target.closest?.('a.rack-item[data-item]');
    if (!item || !form()) return;
    const [down, right] = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -step], ArrowRight: [0, step] }[event.key] ?? [0, 0];
    if (down || right) {
      event.preventDefault();
      if (keyed?.item !== item) keyed = { ...read(item), place: null };
      const { view, unit, left } = keyed.place ?? keyed;
      keyed.place = show(keyed, view, unitAt(keyed, view, rowOf(keyed, view, unit) + down), mirror(keyed, view, within(keyed, mirror(keyed, view, left) + right)));
    } else if (event.key === 'Enter' && keyed?.place) {
      event.preventDefault();
      save(keyed, keyed.place);
      keyed = null;
    } else if (event.key === 'Escape') {
      keyed = null;
      clear();
    }
  });
  document.addEventListener('focusout', event => {
    if (keyed && event.target === keyed.item) { keyed = null; clear(); }
  });
})();
