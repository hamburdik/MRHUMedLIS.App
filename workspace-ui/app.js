(() => {
  'use strict';

  const layers = [
    { id: 'overview', title: 'Overview', type: 'Content Panel', z: 10, keepMounted: true, opacity: 100 },
    { id: 'logs', title: 'Logs', type: 'Console View', z: 5, keepMounted: true, opacity: 100 },
    { id: 'settings', title: 'Settings', type: 'Configuration', z: 1, keepMounted: true, opacity: 100 }
  ];

  let selectedId = 'overview';
  let message = 'Ready';
  let addCount = 0;
  let windowed = false;
  let minimized = false;
  let closed = false;

  const $ = (id) => document.getElementById(id);
  const shell = $('appShell');
  const tabbar = $('tabbar');
  const rowsHost = $('layerRows');
  const surface = $('layerSurface');
  const slider = $('opacity');
  const keepMounted = $('keepMounted');

  const byId = (id) => layers.find((l) => l.id === id);
  const selected = () => byId(selectedId);

  // The active tab stays mounted whatever its pin says; other layers only hold a slot while pinned.
  const isMounted = (layer) => layer.id === selectedId || layer.keepMounted;
  const statusOf = (layer) =>
    layer.id === selectedId ? 'Active' : isMounted(layer) ? 'Background' : 'Unmounted';

  const stack = () => layers.filter(isMounted).sort((a, b) => b.z - a.z);

  const STATUS_CLASS = { Active: 'dot-active', Background: 'dot-background', Unmounted: 'dot-unmounted' };

  function hostLabel() {
    const host = (location.hostname || '').toLowerCase();
    if (!host || !location.port) return 'Localhost:3000';
    const name = host === '127.0.0.1' || host === 'localhost' ? 'Localhost' : host;
    return name + ':' + location.port;
  }

  /** Rebuilding the tabs and rows would drop the caret, so the focused control is re-found by key. */
  function render() {
    const active = document.activeElement;
    const refocusKey = active && active.dataset ? active.dataset.key : null;

    const top = stack();
    const current = selected();
    const status = statusOf(current);
    const rank = top.findIndex((l) => l.id === selectedId) + 1;

    renderTabs();
    renderRows();

    $('layerTitle').textContent = current.title;
    $('layerStatus').innerHTML =
      '<span class="dot ' + STATUS_CLASS[status] + '"></span>' + status;
    $('layerZ').textContent = current.z;
    $('layerCount').textContent = layers.length;

    if (keepMounted.checked !== current.keepMounted) keepMounted.checked = current.keepMounted;
    slider.value = String(current.opacity);
    slider.style.setProperty('--fill', current.opacity + '%');
    $('opacityValue').textContent = current.opacity + '%';
    surface.style.opacity = String(current.opacity / 100);

    $('statusMessage').textContent = message;
    $('statusLayer').textContent = 'Layer ' + rank + ' of ' + top.length + ' active';
    $('statusHost').textContent = hostLabel();

    if (refocusKey) {
      const next = document.querySelector('[data-key="' + CSS.escape(refocusKey) + '"]');
      if (next) next.focus();
    }
  }

  function renderTabs() {
    tabbar.textContent = '';
    layers.forEach((layer, i) => {
      const tab = document.createElement('button');
      tab.type = 'button';
      tab.className = 'tab';
      tab.dataset.key = 'tab:' + layer.id;
      tab.dataset.layer = layer.id;
      tab.id = 'tab-' + layer.id;
      tab.setAttribute('role', 'tab');
      tab.setAttribute('aria-selected', String(layer.id === selectedId));
      tab.setAttribute('aria-controls', 'panel');
      tab.setAttribute('tabindex', layer.id === selectedId ? '0' : '-1');
      tab.textContent = layer.title;
      if (statusOf(layer) === 'Unmounted') {
        const flag = document.createElement('span');
        flag.className = 'tab-flag';
        flag.title = 'Unmounted — not held in the layer stack';
        tab.appendChild(flag);
      }
      tab.addEventListener('click', () => {
        selectedId = layer.id;
        message = layer.title + ' layer focused';
        render();
      });
      tab.addEventListener('keydown', (e) => {
        const dir = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0;
        if (!dir) return;
        e.preventDefault();
        const next = layers[(i + dir + layers.length) % layers.length];
        selectedId = next.id;
        message = next.title + ' layer focused';
        render();
        const el = document.querySelector('[data-key="tab:' + CSS.escape(next.id) + '"]');
        if (el) el.focus();
      });
      tabbar.appendChild(tab);
    });
  }

  function layerRow(layer, status) {
    const tr = document.createElement('tr');
    tr.className = status === 'Active' ? 'is-selected' : status === 'Unmounted' ? 'is-unmounted' : '';
    tr.innerHTML =
      '<td class="col-name"><button type="button" class="row-link"></button></td><td class="col-type"></td>' +
      '<td class="col-num"></td><td class="col-status"><span class="cell-status">' +
      '<span class="dot ' + STATUS_CLASS[status] + '"></span>' + status + '</span></td>';
    const link = tr.querySelector('.row-link');
    link.dataset.key = 'row:' + layer.id;
    link.textContent = layer.title;
    link.setAttribute('aria-current', String(status === 'Active'));
    tr.querySelector('.col-type').textContent = layer.type;
    tr.querySelector('.col-num').textContent = layer.z;
    const pick = () => {
      selectedId = layer.id;
      message = status === 'Unmounted' ? layer.title + ' remounted' : layer.title + ' layer focused';
      render();
    };
    link.addEventListener('click', pick);
    tr.addEventListener('click', (e) => { if (!e.target.closest('.row-link')) pick(); });
    return tr;
  }

  function renderRows() {
    rowsHost.textContent = '';
    stack().forEach((layer) => rowsHost.appendChild(layerRow(layer, statusOf(layer))));
    layers.filter((l) => !isMounted(l)).forEach((layer) => rowsHost.appendChild(layerRow(layer, 'Unmounted')));
  }

  function reorder(direction) {
    const current = selected();
    const others = layers.filter((l) => l.id !== current.id).map((l) => l.z);
    if (!others.length) { message = current.title + ' is the only layer'; render(); return; }
    if (direction > 0) {
      const target = Math.max.apply(null, others) + 1;
      if (current.z >= target) { message = current.title + ' is already at the front'; render(); return; }
      current.z = target;
      message = current.title + ' brought to front (z ' + target + ')';
    } else {
      const target = Math.min.apply(null, others) - 1;
      if (current.z <= target) { message = current.title + ' is already at the back'; render(); return; }
      current.z = target;
      message = current.title + ' sent to back (z ' + target + ')';
    }
    render();
  }

  $('bringFront').addEventListener('click', () => reorder(1));
  $('sendBack').addEventListener('click', () => reorder(-1));

  keepMounted.addEventListener('change', () => {
    const current = selected();
    current.keepMounted = keepMounted.checked;
    message = current.title + (current.keepMounted ? ' pinned to the stack' : ' unpinned — stays only while active');
    render();
  });

  slider.addEventListener('input', () => {
    selected().opacity = Number(slider.value);
    message = selected().title + ' opacity ' + slider.value + '%';
    render();
  });

  $('addLayer').addEventListener('click', () => {
    addCount += 1;
    const minZ = layers.length ? Math.min.apply(null, layers.map((l) => l.z)) : 1;
    const layer = {
      id: 'layer-' + addCount,
      title: 'Layer ' + (layers.length + 1),
      type: 'Custom Panel',
      z: minZ - 1,
      keepMounted: true,
      opacity: 100
    };
    layers.push(layer);
    selectedId = layer.id;
    message = layer.title + ' added at z ' + layer.z;
    render();
    const el = document.querySelector('[data-key="tab:' + CSS.escape(layer.id) + '"]');
    if (el) el.focus();
  });

  function applyWindowState(announce) {
    shell.classList.toggle('is-windowed', windowed && !closed);
    shell.classList.toggle('is-minimized', minimized && !closed);
    shell.classList.toggle('is-closed', closed);
    $('closedNote').hidden = !closed;
    const maxBtn = document.querySelector('[data-window="maximize"]');
    const label = windowed ? 'Maximize' : 'Restore down';
    maxBtn.title = label;
    maxBtn.setAttribute('aria-label', label);
    maxBtn.setAttribute('aria-pressed', String(!windowed));
    if (!announce) return;
    if (closed) message = 'Window closed';
    else if (minimized) message = 'Window minimized';
    else if (windowed) message = 'Window restored down';
    else message = 'Window maximized';
    $('statusMessage').textContent = message;
  }

  document.querySelectorAll('.wc-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      const kind = btn.dataset.window;
      if (kind === 'close') { closed = true; }
      else if (kind === 'minimize') { minimized = !minimized; }
      else { windowed = !windowed; minimized = false; }
      applyWindowState(true);
    });
  });

  $('titlebar').addEventListener('dblclick', (e) => {
    if (e.target.closest('.wc-btn')) return;
    windowed = !windowed;
    minimized = false;
    applyWindowState(true);
  });

  $('reopen').addEventListener('click', () => {
    closed = false;
    minimized = false;
    windowed = false;
    applyWindowState(false);
    message = 'Window reopened';
    render();
  });

  applyWindowState(false);
  render();
})();
