// Floor maps: which names fit, pins that overlap as one group, and searching. Without it, every pin and every name shows.
(() => {
  const near = 28, zooms = [1, 1.5, 2, 3, 4, 6]; // a pin is 28 pixels wide at every zoom
  const searches = {}; // by map, because the page is loaded again after a pin is moved
  const draw = (name, attributes, text) => {
    const element = document.createElementNS('http://www.w3.org/2000/svg', name);
    for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, value);
    if (text !== undefined) element.textContent = text;
    return element;
  };
  const wordsOf = map => (searches[map.dataset.map] ?? '').trim().toLowerCase();
  const nameOf = pin => pin.querySelector(':scope > text');

  // The two that are closest become one, until nothing overlaps.
  const group = (pins, scale) => {
    const groups = pins.map(pin => ({ x: pin.dataset.x * scale.x, y: pin.dataset.y * scale.y, pins: [pin] }));
    for (;;) {
      let best = null;
      for (let i = 0; i < groups.length; i++)
        for (let j = i + 1; j < groups.length; j++) {
          const far = Math.hypot(groups[i].x - groups[j].x, groups[i].y - groups[j].y);
          if (far < near && (!best || far < best.far)) best = { i, j, far };
        }
      if (!best) return groups;
      const [a] = [groups[best.i]], [b] = groups.splice(best.j, 1), all = a.pins.length + b.pins.length;
      a.x = (a.x * a.pins.length + b.x * b.pins.length) / all;
      a.y = (a.y * a.pins.length + b.y * b.pins.length) / all;
      a.pins.push(...b.pins);
    }
  };
  const scaleOf = map => {
    const box = map.querySelector('.map-sheet').getBoundingClientRect();
    return { x: box.width / 100, y: box.height / 100, width: box.width, height: box.height };
  };

  // Where a name can be, from the middle of its pin.
  const spots = wide => [
    { x: 0, y: 31, anchor: 'middle', box: [-wide / 2, 19, wide / 2, 35] },
    { x: 20, y: 4, anchor: 'start', box: [18, -8, 22 + wide, 8] },
    { x: -20, y: 4, anchor: 'end', box: [-22 - wide, -8, -18, 8] },
    { x: 0, y: -21, anchor: 'middle', box: [-wide / 2, -33, wide / 2, -17] },
  ];
  const moved = (box, x, y) => [box[0] + x, box[1] + y, box[2] + x, box[3] + y];
  const overlap = (a, b) => a[0] < b[2] && b[0] < a[2] && a[1] < b[3] && b[1] < a[3];
  const within = (box, scale) => box[0] >= 0 && box[1] >= 0 && box[2] <= scale.width && box[3] <= scale.height;
  const put = (text, spot) => {
    text.setAttribute('x', spot.x);
    text.setAttribute('y', spot.y);
    text.setAttribute('text-anchor', spot.anchor);
  };

  const layout = map => {
    const layer = map.querySelector('.map-pins');
    if (!layer) return;
    const scale = scaleOf(map), words = wordsOf(map);
    if (!scale.width) return;
    unhover();
    map.querySelector('.map-list')?.remove();
    layer.querySelectorAll('[data-made]').forEach(made => made.remove());
    const pins = [...layer.querySelectorAll('.pin')];
    const fits = pin => pin.dataset.find.toLowerCase().includes(words);
    for (const pin of pins) {
      pin.classList.remove('grouped', 'nameless');
      pin.classList.toggle('other', !!words && !fits(pin));
    }
    const isSelected = pin => pin.classList.contains('selected'), isOther = pin => pin.classList.contains('other');
    const loose = pins.filter(pin => !isSelected(pin));
    const groups = [...group(loose.filter(isOther), scale), ...group(loose.filter(pin => !isOther(pin)), scale), ...group(pins.filter(isSelected), scale)];
    const taken = [], single = [];
    for (const one of groups) {
      const half = one.pins.length > 1 ? 18 : 16;
      taken.push([one.x - half, one.y - half, one.x + half, one.y + half]);
      if (one.pins.length === 1) single.push({ pin: one.pins[0], x: one.x, y: one.y });
      else layer.append(drawGroup(one, scale));
    }

    // What matters most chooses first. Then from the top left, so that the same map always looks the same.
    const rank = pin => isSelected(pin) ? 0 : pin.classList.contains('missing') ? 1 : isOther(pin) ? 3 : 2;
    single.sort((a, b) => rank(a.pin) - rank(b.pin) || a.y - b.y || a.x - b.x);
    for (const one of single) one.wide = nameOf(one.pin).getComputedTextLength() + 6;
    const names = ({ pin, x, y, wide }) => {
      const all = spots(wide), free = spot => { const box = moved(spot.box, x, y); return within(box, scale) && !taken.some(other => overlap(box, other)); };
      const spot = all.find(free) ?? (rank(pin) < 2 ? all.find(s => within(moved(s.box, x, y), scale)) ?? all[0] : null);
      pin.classList.toggle('nameless', !spot);
      put(nameOf(pin), spot ?? all[0]);
      if (spot) taken.push(moved(spot.box, x, y));
    };
    const first = single.filter(one => rank(one.pin) < 2);
    first.forEach(names);
    layer.querySelectorAll('.room-name').forEach(name => nameRoom(name, scale, taken));
    single.slice(first.length).forEach(names);

    const found = document.querySelector('[data-map-search] output');
    if (found) found.textContent = words ? `${pins.length - pins.filter(isOther).length} found` : '';
  };

  // Up or down from the middle of the room, until it is clear of the pins and within the walls.
  const nameRoom = (name, scale, taken) => {
    name.classList.remove('nameless');
    const wide = name.getComputedTextLength() + 6, corners = name.dataset.points.split(' ').map(c => c.split(',').map(Number)).map(([x, y]) => [x * scale.x, y * scale.y]);
    const [x, y] = [name.dataset.x * scale.x, name.dataset.y * scale.y];
    const inside = (px, py) => corners.reduce((is, [ax, ay], i) => {
      const [bx, by] = corners[(i + 1) % corners.length];
      return ay > py !== by > py && px < (bx - ax) * (py - ay) / (by - ay) + ax ? !is : is;
    }, false);
    for (let step = 0; step < 21; step++) {
      const down = Math.ceil(step / 2) * (step % 2 ? 18 : -18), box = [x - wide / 2, y + down - 8, x + wide / 2, y + down + 8];
      const fits = inside(box[0], box[1]) && inside(box[2], box[1]) && inside(box[0], box[3]) && inside(box[2], box[3]);
      if (!fits || taken.some(other => overlap(box, other))) continue;
      name.setAttribute('y', down + 4);
      taken.push(box);
      return;
    }
    name.classList.add('nameless');
  };

  const drawGroup = (one, scale) => {
    const place = draw('svg', { x: `${one.x / scale.x}%`, y: `${one.y / scale.y}%`, 'data-made': '' });
    const names = one.pins.map(pin => nameOf(pin).textContent), missing = one.pins.some(pin => pin.classList.contains('missing'));
    const button = draw('g', { class: `pin-group${missing ? ' missing' : ''}${one.pins[0].classList.contains('other') ? ' other' : ''}`, role: 'button', tabindex: 0,
      'aria-label': `${names.length} together: ${names.join(', ')}${missing ? '. Something is missing' : ''}` });
    button.append(draw('title', {}, names.join('\n')), draw('circle', { r: 16 }), draw('text', { class: 'count', y: 5, 'text-anchor': 'middle' }, names.length));
    if (missing) button.append(draw('text', { class: 'mark', x: 16, y: -10, 'text-anchor': 'middle' }, '!'));
    button.pins = one.pins;
    for (const pin of one.pins) pin.classList.add('grouped');
    place.append(button);
    return place;
  };

  // Zooms in until the group falls apart. Pins in the same spot never do, so those are listed.
  const openGroup = (map, button) => {
    const { pins } = button, scale = scaleOf(map), zoom = scale.width / map.clientWidth;
    const middle = key => pins.reduce((sum, pin) => sum + +pin.dataset[key], 0) / pins.length;
    const [x, y] = [middle('x'), middle('y')];
    const next = zooms.find(z => z > zoom + 0.01 && group(pins, { x: scale.x * z / zoom, y: scale.y * z / zoom }).length > 1);
    if (next) {
      map.dispatchEvent(new CustomEvent('map:centre', { bubbles: true, detail: { x, y, zoom: next } }));
      const first = pins[0].classList.contains('grouped') ? [...map.querySelectorAll('.pin-group')].find(g => g.pins.includes(pins[0])) : pins[0];
      first?.focus({ preventScroll: true });
      return;
    }
    const list = document.createElement('ul');
    list.className = 'map-list';
    for (const pin of pins) {
      const link = document.createElement('a'), row = document.createElement('li');
      link.href = pin.getAttribute('href');
      link.textContent = nameOf(pin).textContent + (pin.classList.contains('missing') ? ' (missing)' : '');
      row.append(link);
      list.append(row);
    }
    list.style[x > 50 ? 'right' : 'left'] = `${x > 50 ? 100 - x : x}%`;
    list.style[y > 50 ? 'bottom' : 'top'] = `${y > 50 ? 100 - y : y}%`;
    map.querySelector('.map-list')?.remove();
    map.querySelector('.map-sheet').append(list);
    window.htmx?.process(list);
    list.querySelector('a').focus({ preventScroll: true });
  };

  // The name of a pin without room for one, above everything else.
  let hovered = null;
  const unhover = () => { hovered?.label.remove(); hovered = null; };
  const hover = pin => {
    if (hovered?.pin === pin) return;
    unhover();
    if (!pin?.classList.contains('nameless')) return;
    const map = pin.closest('.map'), scale = scaleOf(map), at = pin.parentElement;
    const label = draw('svg', { class: 'pin-hover', x: at.getAttribute('x'), y: at.getAttribute('y') }), text = draw('text', {}, nameOf(pin).textContent);
    label.append(text);
    map.querySelector('.map-pins').append(label);
    const all = spots(text.getComputedTextLength() + 6);
    put(text, all.find(s => within(moved(s.box, pin.dataset.x * scale.x, pin.dataset.y * scale.y), scale)) ?? all[0]);
    hovered = { pin, label };
  };
  document.addEventListener('pointerover', event => hover(event.target.closest?.('.pin') ?? document.activeElement?.closest?.('.pin')));
  document.addEventListener('pointerdown', unhover);
  document.addEventListener('focusin', event => hover(event.target.closest?.('.pin')));

  document.addEventListener('click', event => {
    const map = event.target.closest('.map'), button = event.target.closest('.pin-group');
    if (button) openGroup(map, button);
    else if (!event.target.closest('.map-list')) document.querySelector('.map-list')?.remove();
  });
  document.addEventListener('keydown', event => {
    const button = event.target.closest?.('.pin-group'), search = event.target.closest?.('[data-map-search]');
    if (button && (event.key === 'Enter' || event.key === ' ')) {
      event.preventDefault();
      openGroup(button.closest('.map'), button);
    } else if (search && event.key === 'Enter') {
      event.preventDefault();
      const first = document.querySelector('.map .pin:not(.other)');
      if (first && wordsOf(first.closest('.map'))) first.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    } else if (event.key === 'Escape') document.querySelector('.map-list')?.remove();
  });
  document.addEventListener('input', event => {
    const map = document.querySelector('.map');
    if (!map || !event.target.closest?.('[data-map-search]')) return;
    searches[map.dataset.map] = event.target.value;
    layout(map);
  });

  const start = () => {
    const map = document.querySelector('.map'), search = document.querySelector('[data-map-search]');
    if (!map?.querySelector('.map-pins')) return;
    if (search?.hidden) {
      search.hidden = false;
      search.querySelector('input').value = searches[map.dataset.map] ?? '';
    }
    layout(map);
  };
  document.addEventListener('map:sized', event => layout(event.target));
  let waiting = 0;
  window.addEventListener('resize', () => { cancelAnimationFrame(waiting); waiting = requestAnimationFrame(start); });
  document.addEventListener('DOMContentLoaded', start);
  document.addEventListener('htmx:afterSettle', start);
  document.fonts?.ready.then(start); // names get their real width
  if (document.readyState !== 'loading') start();
})();
