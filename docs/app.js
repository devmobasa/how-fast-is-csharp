'use strict';

const $ = (id) => document.getElementById(id);
const SVG = 'http://www.w3.org/2000/svg';
const gm = (values) => Math.exp(values.reduce((sum, v) => sum + Math.log(v), 0) / values.length); // geometric mean

const fmtMs = (v) => v >= 1000
  ? `${(v / 1000).toLocaleString('en-US', { maximumFractionDigits: 2, minimumFractionDigits: 2 })} s`
  : `${v.toLocaleString('en-US', { maximumFractionDigits: 1, minimumFractionDigits: 1 })} ms`;
const fmtX = (v) => `${v.toFixed(2)}×`;

// Workloads whose key does not read well as a name; the others are capitalized, with spaces for underscores.
const WORKLOAD_NAMES = {
  nearest: 'Nearest 8', point: 'Point queries', move: 'Moving objects', search_miss: 'Search, empty space'
};
const workloadName = (w) => WORKLOAD_NAMES[w] ?? (w[0].toUpperCase() + w.slice(1).replaceAll('_', ' '));

// Create an HTML element with the given attributes and children; "on..." attributes add event listeners.
function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === 'class') node.className = v;
    else if (k === 'style') node.style.cssText = v;
    else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
    else node.setAttribute(k, v);
  }

  node.append(...children);

  return node;
}

function svg(tag, attrs = {}, text) {
  const node = document.createElementNS(SVG, tag);
  for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, v);
  if (text !== undefined) node.textContent = text;

  return node;
}

// The tooltip for the dots of the workload chart.
const tip = {
  node: null,
  show(text, x, y) {
    this.node.textContent = text;
    this.node.style.left = `${x}px`;
    this.node.style.top = `${y}px`;
    this.node.hidden = false;
  },
  hide() { this.node.hidden = true; },
};

// Score each program on every data structure and on the whole suite (geometric means), and rank them.
function model(data) {
  // Only the programs that were timed on every data structure are compared.
  const impls = data.implementations.filter((impl) => data.structures.every((s) => s.times_ms[impl.id]));
  const scores = {};
  for (const s of data.structures) {
    scores[s.key] = Object.fromEntries(impls.map((impl) => [impl.id, gm(s.times_ms[impl.id])]));
  }

  const suite = Object.fromEntries(
    impls.map((impl) => [impl.id, gm(data.structures.map((s) => scores[s.key][impl.id]))])
  );

  const ranked = [...impls].sort((a, b) => suite[a.id] - suite[b.id]);

  return { impls, ranked, scores, suite };
}

const shortName = (impl) => impl.id === 'original' ? 'C# orig.' : impl.label;
const isCs = (impl) => impl.id === 'updated' || impl.id === 'original';

function renderStats(m) {
  const i = m.ranked.findIndex((impl) => impl.id === 'updated');
  const values = [fmtMs(m.suite.updated), `#${i + 1} of ${m.ranked.length}`, fmtX(m.suite.original / m.suite.updated)];
  [...$('stats').querySelectorAll('dd')].forEach((dd, k) => { dd.textContent = values[k]; });

  // A place decided by less than 1% is within run-to-run noise, so name the programs it is tied with.
  const near = [m.ranked[i - 1], m.ranked[i + 1]].filter(
    (impl) => impl && Math.abs(m.suite[impl.id] / m.suite.updated - 1) < 0.01
  );
  if (near.length) $('stats').querySelectorAll('dd')[1].append(
    el('span', { class: 'tie' }, `tied with ${near.map((impl) => impl.label).join(' and ')}`)
  );
}

function renderBoard(m) {
  const fastest = m.suite[m.ranked[0].id];
  $('board').replaceChildren(...m.ranked.map((impl, i) => {
    const score = m.suite[impl.id];
    // The bar's width is relative to the fastest program, and each bar starts growing 40 ms after the one above.
    const fill = el('span', { class: 'fill', style: `--w:${(100 * fastest / score).toFixed(2)}%;--d:${i * 40}ms` });
    const rel = i === 0 ? 'fastest' : fmtX(score / fastest);
    const cls = isCs(impl) ? `csharp ${impl.id}` : '';

    return el('li', { class: cls },
      el('span', { class: 'rank' }, String(i + 1)),
      el('span', { class: 'name' }, impl.label),
      el('span', { class: 'bar', 'aria-hidden': 'true' }, fill),
      el('span', { class: 'ms' }, fmtMs(score)),
      el('span', { class: 'rel' }, rel));
  }));
}

// Ball colors and logos follow the original benchmark page; C# original gets a lighter C# purple.
const RACE = {
  updated: ['csharp', '#a35cff'], original: ['csharp', '#d6bcff'], c: ['c', '#2f8fff'], cpp: ['cpp', '#ef4fd6'],
  zig: ['zig', '#7ed321'], rust: ['rust', '#ff8a3d'], swift: ['swift', '#4a4de8'], go: ['go', '#14cfc0'],
  java: ['java', '#f23d4c'], node: ['node', '#1fa855'], bun: ['bun', '#fff1d0'], python: ['python', '#ffdd33'],
};

// Same race as on the original benchmark page: each ball crosses its lane in the
// program's time, scaled so the fastest takes 1 second.
function renderRace(m) {
  const fastest = m.suite[m.ranked[0].id];
  $('race').replaceChildren(...m.ranked.map((impl) => {
    const score = m.suite[impl.id];
    const [logo, color] = RACE[impl.id] ?? [null, '#ccc'];

    return el(
      'div',
      { class: `lane ${impl.id}`, title: `${impl.label}: ${fmtMs(score)}, ${fmtX(score / fastest)} the fastest time` },
      logo ? el('img', { class: 'logo', alt: '', src: `logos/${logo}.svg` }) : el('span'),
      el('span', { class: 'who' }, `${impl.label} (${Math.round(score).toLocaleString('en-US')}ms)`),
      el('span', { class: 'track' },
        el('span', {
          class: 'ball',
          style: `--t:${(score / fastest).toFixed(3)}s;--at:${(fastest / score).toFixed(4)};background:${color}`
        }))
    );
  }));
}

function shade(ratio) {
  // White for the fastest, darkening to a deep gray at four times the fastest time.
  const t = Math.min(1, Math.log(ratio) / Math.log(4));
  const light = 98 - t * 66;

  return { bg: `hsl(40 4% ${light}%)`, fg: light < 58 ? '#ffffff' : '#141414' };
}

function renderMatrix(data, m, onSelect) {
  const cols = m.ranked;
  const head = el('tr', {}, el('th', { scope: 'col' }, el('span', { class: 'sr' }, '')));
  for (const impl of cols) head.append(el('th', { scope: 'col', class: isCs(impl) ? 'cs' : '' }, shortName(impl)));

  // One table row: each program's time divided by the best time in the row, shaded by that ratio.
  const row = (label, values, key) => {
    const best = Math.min(...values);

    // The name of a data structure is a button that shows its workloads.
    const title = key
      ? el('th', { scope: 'row' }, el('button', { type: 'button', onclick: () => onSelect(key, true) }, label))
      : el('th', { scope: 'row' }, label);

    const tr = el('tr', key ? { 'data-key': key } : {}, title);
    values.forEach((v, i) => {
      const ratio = v / best;
      const { bg, fg } = shade(ratio);
      const classes = [ratio === 1 ? 'best' : '', isCs(cols[i]) ? 'cs' : ''].join(' ').trim();

      const cell = el('td', { class: classes, title: `${cols[i].label}: ${fmtMs(v)}` },
        el('span', { style: `--c:${bg};--t:${fg}` }, ratio < 10 ? ratio.toFixed(2) : ratio.toFixed(1)));

      tr.append(cell);
    });

    return tr;
  };

  const body = el('tbody', {},
    ...data.structures.map((s) => row(s.name, cols.map((impl) => m.scores[s.key][impl.id]), s.key)));

  const foot = el('tfoot', {}, row('Suite', cols.map((impl) => m.suite[impl.id])));
  $('matrix').replaceChildren(el('thead', {}, head), body, foot);
}

// Axis ticks at 1, 2 and 5 times each power of ten between lo and hi.
function ticks(lo, hi) {
  const out = [];
  for (let e = Math.floor(Math.log10(lo)); e <= Math.ceil(Math.log10(hi)); e++) {
    for (const f of [1, 2, 5]) {
      const v = f * 10 ** e;
      if (v >= lo && v <= hi) out.push(v);
    }
  }

  return out;
}

function renderStrips(data, m, s) {
  // Draw at the real container width so text stays legible; narrow screens put labels above each strip.
  const W = Math.max(320, Math.round($('strips').clientWidth || 1000));
  const compact = W < 640;
  const left = compact ? 8 : 178, right = compact ? 8 : 132, rowH = compact ? 56 : 42, top = 26;
  const plotW = W - left - right;

  // A log scale for the times, with some room beyond the fastest and the slowest.
  const all = m.impls.flatMap((impl) => s.times_ms[impl.id]);
  const lo = Math.min(...all) * 0.85, hi = Math.max(...all) * 1.15;
  const x = (v) => left + plotW * (Math.log(v) - Math.log(lo)) / (Math.log(hi) - Math.log(lo));

  // The chart, with a grid line and a time label for each tick.
  const H = top + rowH * s.workloads.length + 6;
  const root = svg('svg', { viewBox: `0 0 ${W} ${H}`, role: 'img', 'aria-label': `${s.name} workload times by build` });
  for (const t of ticks(lo, hi)) {
    root.append(svg('line', { class: 'grid', x1: x(t), x2: x(t), y1: top - 6, y2: H - 4 }));

    // Narrow screens label only the powers of ten when there are many ticks.
    if (compact && ![1, 10, 100, 1000, 10000].includes(t) && ticks(lo, hi).length > 6) continue;
    root.append(svg('text', { class: 'tick', x: x(t), y: 12, 'text-anchor': 'middle' },
      t >= 1000 ? `${t / 1000} s` : `${t} ms`));
  }

  // One strip for each workload: small dots for the other programs, and large dots for both C# versions.
  const refs = m.impls.filter((impl) => !isCs(impl));
  s.workloads.forEach((w, i) => {
    // Every other strip gets a background.
    const y = top + i * rowH + rowH / 2;
    if (i % 2 === 0) root.append(
      svg('rect', { class: 'row-bg', x: 0, y: y - rowH / 2, width: W, height: rowH, rx: 6 })
    );

    // On narrow screens the workload's name goes above the dots.
    const dotY = compact ? y + 9 : y;
    root.append(svg('text', { class: 'label', x: compact ? 8 : 10, y: compact ? y - 12 : y + 4 }, workloadName(w)));

    // The time of C# new and its place among all programs.
    const times = m.impls.map((impl) => [impl, s.times_ms[impl.id][i]]).sort((a, b) => a[1] - b[1]);
    const rank = times.findIndex(([impl]) => impl.id === 'updated') + 1;
    const upd = s.times_ms.updated[i], orig = s.times_ms.original[i];
    if (compact) {
      root.append(svg('text', { class: 'sub', x: W - 8, y: y - 12, 'text-anchor': 'end' }, `${fmtMs(upd)} · #${rank}`));
    } else {
      root.append(svg('text', { class: 'label', x: W - 10, y: y - 1, 'text-anchor': 'end' }, fmtMs(upd)));
      root.append(svg('text', { class: 'sub', x: W - 10, y: y + 14, 'text-anchor': 'end' },
        `C# is #${rank} of ${times.length}`));
    }

    // The other programs' dots sit at three heights, so that close ones stay visible.
    refs.forEach((impl, j) => {
      const v = s.times_ms[impl.id][i];
      const dy = ((j % 3) - 1) * 6;
      root.append(svg('circle', {
        class: 'ref', cx: x(v), cy: dotY + dy, r: compact ? 3.5 : 4.5,
        'data-tip': `${impl.label} · ${workloadName(w)} · ${fmtMs(v)}`
      }));
    });

    // Both C# versions, joined by a line when they are far enough apart.
    if (Math.abs(x(orig) - x(upd)) > 8) root.append(
      svg('line', { class: 'link', x1: x(orig), x2: x(upd), y1: dotY, y2: dotY })
    );

    root.append(svg('circle', {
      class: 'orig', cx: x(orig), cy: dotY, r: compact ? 5 : 6,
      'data-tip': `C# original · ${workloadName(w)} · ${fmtMs(orig)}`
    }));

    root.append(svg('circle', {
      class: 'upd', cx: x(upd), cy: dotY, r: compact ? 5.5 : 6.5,
      'data-tip': `C# new · ${workloadName(w)} · ${fmtMs(upd)} (${fmtX(orig / upd)} faster than the original)`
    }));
  });

  // Show the tooltip of the dot under the pointer, and highlight the dot if it belongs to another program.
  root.addEventListener('pointermove', (event) => {
    const target = event.target.closest('[data-tip]');
    for (const node of root.querySelectorAll('.hot')) node.classList.remove('hot');
    if (!target) return tip.hide();

    if (target.classList.contains('ref')) target.classList.add('hot');
    const box = target.getBoundingClientRect();
    tip.show(target.dataset.tip, box.left + box.width / 2, box.top);
  });

  root.addEventListener('pointerleave', () => tip.hide());
  $('strips').replaceChildren(root);

  // The same times as a table.
  const cols = m.ranked;
  const head = el('tr', {},
    el('th', { scope: 'col' }, 'Workload'),
    ...cols.map((impl) => el('th', { scope: 'col' }, shortName(impl))));

  const rows = s.workloads.map((w, i) => el('tr', {},
    el('th', { scope: 'row' }, workloadName(w)),
    ...cols.map((impl) => el('td', { class: isCs(impl) ? 'cs' : '' }, fmtMs(s.times_ms[impl.id][i])))));

  $('times').replaceChildren(el('thead', {}, head), el('tbody', {}, ...rows));
}

function renderChanges(data, m) {
  const items = data.structures.map((s) => {
    const before = m.scores[s.key].original, after = m.scores[s.key].updated;
    const speed = before / after;

    // A small bar for each workload, scaled so that the largest speed-up (or 1.5×, if larger) is full height.
    const per = s.workloads.map((_, i) => s.times_ms.original[i] / s.times_ms.updated[i]);
    const top = Math.max(1.5, ...per);
    const spark = el('div', { class: 'spark', 'aria-hidden': 'true' },
      ...per.map((r, i) => el('i', {
        class: r > 1.02 ? 'up' : '',
        style: `height:${Math.max(6, 100 * Math.min(r, top) / top)}%`,
        title: `${workloadName(s.workloads[i])}: ${fmtX(r)}`
      })));

    return el('li', {},
      el('h3', {}, s.name),
      el('div', { class: 'delta' },
        el('span', { class: `speed${speed < 1.02 ? ' flat' : ''}` }, fmtX(speed)),
        el('span', { class: 'fromto' }, `${fmtMs(before)} → ${fmtMs(after)}`)),
      el('p', {}, s.change?.summary ?? 'No change from the original code.'),
      spark);
  });

  $('change-list').replaceChildren(...items);
}

// The note on C# new times that were measured after the full run, or '' when there are none.
function updateNote(data) {
  const updated = data.structures.filter((s) => s.csharp_update);
  if (!updated.length) return '';

  const day = (iso) => new Date(iso).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' });
  const names = new Map(data.implementations.map((i) => [i.id, i.label]));
  const list = (items) => (items.length > 1 ? `${items.slice(0, -1).join(', ')} and ${items.at(-1)}` : items[0]);

  // The check programs, the dates of the new runs, and how much each data structure was adjusted.
  const checks = list(
    [...new Set(updated.flatMap((s) => Object.keys(s.csharp_update.checks)))].map((id) => names.get(id) ?? id)
  );

  const dates = [...new Set(updated.map((s) => day(s.csharp_update.recorded_utc)))];

  const each = updated.map((s) => {
    const pct = (s.csharp_update.scale - 1) * 100;
    const name = s.name[1] === '-' ? s.name : s.name[0].toLowerCase() + s.name.slice(1);

    return `${name} ${pct >= 0 ? '+' : '\u2212'}${Math.abs(pct).toFixed(1)}%`;
  });

  return `After later code changes, C# new was timed again on ${list(dates)} for ${
    updated.length === 1 ? 'one data structure' : `${updated.length} data structures`
  }. Each time, ${
    checks
  } ran beside it. The new C# times were adjusted by how much those programs had moved since the full run (${
    list(each)
  }). The other programs keep their timings from the full run.`;
}

function renderMethod(data) {
  const mc = data.machine, me = data.method;
  const paras = [
    `All tests ran on a ${mc.cpu} running Linux. Each program ran alone, on the same CPU core. Both C# versions were built the same way (NativeAOT), so only the code is different.`,
    `${
      me.interleaved
        ? 'For each data structure, the 12 programs ran in order, then in reverse order, then in order again. '
        : ''
    }Each program ran every test once to warm up and once for timing, which gives ${
      me.samples_per_workload
    } timings per test.`,
    me.quiet_gate
      ? 'Before each run, the script waited until the computer was almost idle: at least 90% idle overall, and the test core at least 97% idle. It also watched the computer during each run. If it got busy, that run was thrown away and done again.'
      : '',
    'Every run had to give exactly the same results as the original C# code.',
    updateNote(data),
    'Scoring: each test uses the middle of its timings (the median). A data structure\u2019s score combines its 10 tests, and the overall score combines the 9 data structures. Both use a geometric mean, so making any test twice as fast counts the same.',
  ].filter(Boolean);

  $('method-text').replaceChildren(...paras.map((p) => el('p', {}, p)));

  // The table of build commands and versions.
  const head = el('tr', {}, ...['Program', 'Build command', 'Version'].map((t) => el('th', { scope: 'col' }, t)));

  const rows = data.implementations.map((impl) => el('tr', {},
    el('td', {}, impl.label), el('td', {}, impl.build), el('td', {}, impl.version ?? '')));

  $('builds').replaceChildren(el('thead', {}, head), el('tbody', {}, ...rows));

  $('generated').textContent = `Results from ${new Date(data.recorded_utc ?? data.generated_utc)
    .toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' })}`;
}

// Mark the menu link of the section that is near the middle of the screen.
function trackNav() {
  const links = [...document.querySelectorAll('nav a')];
  const observer = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      for (const link of links) link.toggleAttribute('aria-current', link.hash === `#${entry.target.id}`);
      for (const link of links) if (link.hasAttribute('aria-current')) link.setAttribute('aria-current', 'true');
    }
  }, { rootMargin: '-40% 0px -55% 0px' });
  for (const link of links) observer.observe($(link.hash.slice(1)));
}

async function main() {
  tip.node = $('tip');
  const response = await fetch('data/results.json');
  if (!response.ok) throw new Error(`HTTP ${response.status}`);

  const data = await response.json();
  const m = model(data);
  $('preview-banner').hidden = !data.preview;
  renderStats(m);
  renderBoard(m);
  renderRace(m);

  // Selecting a data structure draws its workloads, and marks it in the picker and in the table.
  const picker = $('picker');
  const select = (key, scroll = false) => {
    const s = data.structures.find((x) => x.key === key);
    for (const b of picker.children) b.setAttribute('aria-pressed', String(b.dataset.key === key));
    for (const tr of document.querySelectorAll('#matrix tbody tr'))
      tr.classList.toggle('selected', tr.dataset.key === key);
    renderStrips(data, m, s);

    if (scroll) $('workloads').scrollIntoView({
      behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth'
    });
  };

  picker.replaceChildren(...data.structures.map((s) => el('button', {
    type: 'button', 'data-key': s.key, 'aria-pressed': 'false', onclick: () => select(s.key)
  }, s.name)));

  renderMatrix(data, m, select);

  // Start with the data structure where C# gained the most.
  const worst = data.structures.reduce((a, b) =>
    (m.scores[a.key].original / m.scores[a.key].updated) >= (m.scores[b.key].original / m.scores[b.key].updated)
      ? a : b);

  select(worst.key);

  // Draw the workloads again when the chart's width changes by 8 pixels or more.
  let width = $('strips').clientWidth, pending = 0;
  new ResizeObserver(() => {
    cancelAnimationFrame(pending);
    pending = requestAnimationFrame(() => {
      if (Math.abs($('strips').clientWidth - width) < 8) return;
      width = $('strips').clientWidth;
      select(picker.querySelector('[aria-pressed="true"]').dataset.key);
    });
  }).observe($('strips'));

  renderChanges(data, m);
  renderMethod(data);
  trackNav();
  $('status').textContent = '';
}

main().catch((error) => {
  $('status').textContent = 'Could not load the results. Open this page through a web server, then reload it.';
  console.error(error);
});
