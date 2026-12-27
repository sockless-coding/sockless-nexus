// Moving things in a rack by dragging or with the arrow keys. It only fills in the form of the page; the server decides.
(() => {
  const unitHeight = 24, left = 24, wide = 248;
  let drag = null, keyed = null, moved = false;

  const form = () => document.getElementById('rack-move');
  const read = item => {
    const view = item.closest('.rack-view');
    return { item, id: item.dataset.item, unit: +item.dataset.unit, height: +item.dataset.height, half: item.dataset.half === 'true', view };
  };

  const isTaken = (thing, view, unit) => [...document.querySelectorAll('a.rack-item')].map(read).some(other =>
    other.id !== thing.id && other.unit <= unit + thing.height - 1 && unit <= other.unit + other.height - 1
      && (other.view.dataset.face === view.dataset.face || !other.half || !thing.half));

  const clamp = (thing, view, unit) => Math.max(1, Math.min(unit, +view.dataset.units - thing.height + 1));
  const rowOf = (thing, view, unit) => view.dataset.fromTop === 'true' ? unit - 1 : +view.dataset.units - (unit + thing.height - 1);
  const unitAt = (thing, view, row) => clamp(thing, view, view.dataset.fromTop === 'true' ? row + 1 : +view.dataset.units - row - thing.height + 1);

  const clear = () => document.querySelectorAll('.rack-target').forEach(e => e.remove());
  const show = (thing, view, unit) => {
    clear();
    const taken = isTaken(thing, view, unit), y = rowOf(thing, view, unit) * unitHeight + 2, height = thing.height * unitHeight - 2;
    const make = (name, values) => {
      const element = document.createElementNS('http://www.w3.org/2000/svg', name);
      for (const [key, value] of Object.entries(values)) element.setAttribute(key, value);
      return element;
    };
    const target = make('g', { class: taken ? 'rack-target taken' : 'rack-target' });
    const word = make('text', { x: left + wide / 2, y: y + height / 2 + 5, 'text-anchor': 'middle' });
    word.textContent = taken ? 'taken' : `${unit}`;
    target.append(make('rect', { x: left + 1, y, width: wide - 2, height }), word);
    view.append(target);
    return { view, unit, taken };
  };

  const save = (thing, place) => {
    clear();
    if (place.taken || (place.unit === thing.unit && place.view === thing.view)) return;
    const fields = form().elements;
    fields.mounted.value = thing.id;
    fields.unit.value = place.unit;
    fields.face.value = place.view.dataset.face;
    form().requestSubmit();
  };

  // A finger scrolls the page. On a phone, the form of the item does the same.
  document.addEventListener('pointerdown', event => {
    moved = false;
    const item = event.target.closest('a.rack-item');
    if (!item || !form() || event.button !== 0 || event.pointerType === 'touch') return;
    const thing = read(item);
    drag = { ...thing, x: event.clientX, y: event.clientY, grip: Math.floor((event.clientY - item.getBoundingClientRect().top) / unitHeight), place: null };
  });
  document.addEventListener('pointermove', event => {
    if (!drag) return;
    if (!drag.place && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 5) return;
    moved = true;
    const view = document.elementFromPoint(event.clientX, event.clientY)?.closest('.rack-view') ?? drag.place?.view ?? drag.view;
    const row = Math.floor((event.clientY - view.getBoundingClientRect().top) / unitHeight) - drag.grip;
    drag.place = show(drag, view, unitAt(drag, view, row));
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
    const item = event.target.closest?.('a.rack-item');
    if (!item || !form()) return;
    const step = { ArrowUp: -1, ArrowDown: 1 }[event.key];
    if (step) {
      event.preventDefault();
      if (keyed?.item !== item) keyed = { ...read(item), place: null };
      const { view, unit } = keyed.place ?? keyed;
      keyed.place = show(keyed, view, unitAt(keyed, view, rowOf(keyed, view, unit) + step));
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
