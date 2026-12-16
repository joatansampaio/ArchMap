/* global d3 */
(() => {
	const data = window.ARCH_GRAPH;
	const svg = d3.select('#map');
	const tooltip = document.getElementById('tooltip');

	const KINDS = [
		{ key: 'ref', label: 'Type references', on: false },
		{ key: 'message', label: 'Messages (bus, mediator)', on: true },
		{ key: 'actor', label: 'Actor messages (Tell, Ask)', on: true },
		{ key: 'db-write', label: 'Table writes', on: true },
		{ key: 'db-read', label: 'Table reads', on: false },
		{ key: 'violation', label: 'Problem and rule links', on: true },
	];
	// The top folders of the map: one per project, in scan order, then the tables. Each gets a colour slot.
	const PROJECTS = Object.fromEntries([...(window.ARCH_GRAPH.projects ?? []).map(p => [p.prefix, p.label]), ['db', 'Database tables']]);
	const projectSlot = key => (key === 'db' ? 'db' : Object.keys(PROJECTS).indexOf(key) % 8);
	// What the analysis calls each module and class, and the colour it gets on the map.
	const CLASS_COLORS = {
		deep: '#1f8a4c', medium: '#8fbf9f', shallow: '#d9534f', toolkit: '#8a6fd1', data: '#b8b8b2', contracts: '#a9b8c9', closed: '#d6d6d0',
		ok: '#8fbf9f', 'god class': '#b3261e', 'low cohesion': '#e8833a', 'helper bag': '#8a6fd1', 'complex method': '#e5b53a',
		'long parameter list': '#e5b53a', 'deep inheritance': '#e5b53a',
	};
	const SEQUENTIAL = ['#cce3fd', '#9dc8f7', '#6aabf1', '#338ced', '#2370cd', '#1757ac', '#0e3d7e'];
	// Map settings (connections, detail, lines, colour) are kept in localStorage when you change them,
	// so a reload keeps them. Changes the page makes itself, such as a problem's view, are not kept.
	const SETTINGS_KEY = 'arch-map.settings';
	const saved = JSON.parse(localStorage.getItem(SETTINGS_KEY) ?? '{}');
	const kindOn = new Map(KINDS.map(k => [k.key, saved.kinds?.[k.key] ?? k.on]));

	// ---- hierarchy -------------------------------------------------------
	const root = d3.stratify()
		.id(d => String(d.id))
		.parentId(d => (d.parent < 0 ? null : String(d.parent)))(data.nodes);
	const byId = new Map();
	const byPath = new Map();
	root.each(n => {
		byId.set(n.data.id, n);
		byPath.set(n.data.path, n);
		n.path = n.ancestors().reverse();
		n.project = n.depth === 0 ? null : n.path[1].data.name;
		n.allChildren = n.children;
	});
	const edges = data.edges.filter(e => byId.has(e.s) && byId.has(e.t));

	// ---- hiding ----------------------------------------------------------
	// Hidden bubbles are taken out of the tree and the rest is packed again, so what
	// is left fills the map. Paths survive a rescan, so the choice is kept in localStorage.
	const HIDDEN_KEY = 'arch-map.hidden';
	const hidden = new Set(JSON.parse(localStorage.getItem(HIDDEN_KEY) ?? '[]'));
	// The problem shown on the map. Its view hides everything else for a while, without
	// touching what you hid yourself.
	let problemView = null;
	const problemHidden = new Set();
	const activeHidden = () => (problemView ? problemHidden : hidden);

	function applyHidden() {
		root.each(n => {
			n.visible = false;
		});
		const prune = n => {
			n.visible = true;
			if (!n.allChildren) {
				return true;
			}
			const kept = n.allChildren.filter(c => !activeHidden().has(c.data.path) && prune(c));
			for (const c of n.allChildren) {
				if (!kept.includes(c)) {
					conceal(c);
				}
			}
			n.children = kept.length > 0 ? kept : undefined;
			return kept.length > 0 || n.data.kind !== 'group' || n.depth === 0;
		};
		const conceal = n => {
			n.visible = false;
			for (const c of n.allChildren ?? []) {
				conceal(c);
			}
		};
		prune(root);
		root.sum(d => (d.kind === 'group' ? 0 : Math.max(d.loc, 6)));
		root.sort((a, b) => b.value - a.value);
		place(root, 500, 500, 500);
		computeStats();
	}

	/// Lays out the tree so that each circle's area is exactly proportional to its lines among its siblings.
	/// d3.pack sizes a folder by the circle that encloses its children, so folders with many small subfolders
	/// came out up to three times too big. Here a folder gets its true size, and its children, packed at their
	/// own true sizes, are scaled to fit inside it.
	function place(node, x, y, r) {
		node.x = x;
		node.y = y;
		node.r = r;
		if (!node.children) {
			return;
		}
		const gap = node.depth === 0 ? 0.06 : 0.04;
		const circles = node.children.map(c => ({ node: c, r: Math.sqrt(c.value) * (1 + gap) }));
		d3.packSiblings(circles);
		const enclosing = d3.packEnclose(circles);
		const inner = r * (node.depth === 0 ? 0.98 : 0.94);
		const k = inner / enclosing.r;
		for (const c of circles) {
			place(c.node, x + (c.x - enclosing.x) * k, y + (c.y - enclosing.y) * k, (c.r / (1 + gap)) * k);
		}
	}

	function saveHidden() {
		localStorage.setItem(HIDDEN_KEY, JSON.stringify([...hidden]));
	}

	// ---- undo ------------------------------------------------------------
	// U undoes the last hide (not Ctrl+Z: Vivaldi takes that to reopen a closed tab).
	// Hides are the only steps that can be undone: any other
	// change to what is hidden clears the stack, so no other undo has to be worked out.
	const undoStack = [];

	function undo() {
		const step = undoStack.pop();
		if (step) {
			step();
		}
	}

	function hide(paths) {
		const added = paths.filter(p => !hidden.has(p));
		for (const p of added) {
			hidden.add(p);
		}
		if (added.length > 0) {
			undoStack.push(() => {
				for (const p of added) {
					hidden.delete(p);
				}
				changedHidden();
			});
		}
		changedHidden();
	}

	function unhide(paths) {
		undoStack.length = 0;
		for (const p of paths) {
			hidden.delete(p);
		}
		changedHidden();
	}

	/// Shows only these bubbles (and what is inside them): everything else is hidden.
	function showOnly(nodes) {
		const keep = new Set(nodes.flatMap(n => n.path));
		undoStack.length = 0;
		hidden.clear();
		for (const n of keep) {
			for (const c of n.allChildren ?? []) {
				if (!keep.has(c) && !nodes.some(k => isInside(c, k))) {
					hidden.add(c.data.path);
				}
			}
		}
		picked.clear();
		changedHidden();
	}

	/// Each term is a name or path end, such as "Orders, Billing, Shop.Domain/Shipping".
	/// The shallowest match wins, so "Orders" means the module, not a class inside it.
	function findByTerm(term) {
		const t = term.trim().toLowerCase().replace(/\/+$/, '');
		const all = [...byPath.values()].filter(n => n.depth > 0);
		const tries = [
			n => n.data.path.toLowerCase() === t || n.data.name.toLowerCase() === t,
			n => n.data.path.toLowerCase().endsWith('/' + t),
			n => t.endsWith('s') && n.data.name.toLowerCase() === t.slice(0, -1),
			n => n.data.name.toLowerCase().startsWith(t),
		];
		for (const test of tries) {
			const hits = all.filter(test).sort((a, b) => a.depth - b.depth);
			if (hits.length) {
				return hits.filter(h => h.depth === hits[0].depth);
			}
		}
		return [];
	}

	const picked = new Set();

	function renderOnly() {
		const btn = document.getElementById('only-picked');
		btn.hidden = picked.size === 0;
		btn.textContent = `Show only picked (${picked.size})`;
		gNodes.selectAll('circle.node').classed('picked', c => picked.has(c));
	}

	/// Hides every sibling of the node and of each of its ancestors, so only it is left.
	function hideAllBut(n) {
		const paths = [];
		for (const a of n.path.slice(1)) {
			for (const s of a.parent.allChildren) {
				if (s !== a) {
					paths.push(s.data.path);
				}
			}
		}
		hide(paths);
	}

	function changedHidden() {
		saveHidden();
		applyHidden();
		while (!focus.visible) {
			focus = focus.parent;
		}
		if (selected && !selected.visible) {
			selected = null;
		}
		flagged = new Set([...flagged].filter(id => byId.get(id).visible));
		renderHidden();
		renderDetails();
		zoom(focus);
	}
	const kindCounts = d3.rollup(edges, v => v.length, e => e.k);

	/// Numbers for each visible bubble, from the leaves still shown inside it.
	function computeStats() {
		root.each(n => {
			n.typeCount = n.leaves().filter(l => l.data.kind !== 'group').length;
		});
	}

	applyHidden();

	// ---- state -----------------------------------------------------------
	let focus = root;
	let view = [root.x, root.y, root.r * 2];
	let detail = saved.detail ?? 2;
	let minLinks = 1;
	const BUSY = 60;
	let colorBy = saved.colorBy ?? 'project';
	function saveSettings() {
		localStorage.setItem(SETTINGS_KEY, JSON.stringify({ kinds: Object.fromEntries(kindOn), detail, minLinks, colorBy }));
	}
	let selected = null;
	let flagged = new Set();
	let analysisClass = new Map();
	let analysisInfo = new Map();
	// Uses an AI-contracted module forbids (the same checks as the build's analyzer). They are drawn
	// as rule lines all the time, next to whatever a problem or a rules run adds.
	const CONTRACT_RULES = {
		TMLY001: 'Type outside Contract and AiImpl',
		TMLY002: 'AiImpl uses something outside its contract',
		TMLY003: 'Code outside the module uses AiImpl',
		TMLY004: 'Contract exposes an AiImpl type',
	};
	const contractBreaks = (data.breaks ?? []).map(b => ({ fromId: b.s, toId: b.t, rule: CONTRACT_RULES[b.rule] ?? b.rule }));
	const hasContracts = data.nodes.some(n => n.zone);
	let violations = [...contractBreaks];
	kindCounts.set('violation', contractBreaks.length);
	let shown = [];
	let links = [];
	let width = 0;
	let height = 0;

	const gEdges = svg.append('g').attr('class', 'edges');
	const gNodes = svg.append('g').attr('class', 'nodes');
	// Stripes over an AiImpl bubble: the code agents may change.
	const gZones = svg.append('g').attr('class', 'zones');
	// Wide invisible copies of the lines, above the bubbles, so a line is easy to hover and click.
	const gEdgeHits = svg.append('g').attr('class', 'edge-hits');
	const gLabels = svg.append('g').attr('class', 'labels');
	const defs = svg.append('defs');
	defs.append('pattern')
		.attr('id', 'ai-hatch')
		.attr('patternUnits', 'userSpaceOnUse')
		.attr('width', 8)
		.attr('height', 8)
		.attr('patternTransform', 'rotate(45)')
		.append('rect')
		.attr('width', 3)
		.attr('height', 8)
		.attr('class', 'ai-hatch-stripe');
	for (const k of KINDS) {
		defs.append('marker')
			.attr('id', `arrow-${k.key}`)
			.attr('viewBox', '0 0 10 10')
			.attr('refX', 9)
			.attr('refY', 5)
			.attr('markerUnits', 'userSpaceOnUse')
			.attr('markerWidth', 9)
			.attr('markerHeight', 9)
			.attr('orient', 'auto-start-reverse')
			.append('path')
			.attr('d', 'M0,0L10,5L0,10z')
			.style('fill', `var(--edge-${k.key})`);
	}

	// ---- which nodes and links to show ------------------------------------
	function isInside(n, ancestor) {
		return n.path[ancestor.depth] === ancestor;
	}

	/// The bubble a node is drawn as at the current zoom: inside the focus, its
	/// ancestor `detail` levels below the focus; outside, its ancestor beside the focus path.
	function representative(n) {
		if (isInside(n, focus)) {
			return n.path[Math.min(n.depth, focus.depth + detail)];
		}
		let lca = 0;
		while (lca < focus.depth && n.path[lca + 1] === focus.path[lca + 1]) {
			lca++;
		}
		return n.path[Math.min(n.depth, lca + 1)];
	}

	function computeShown() {
		const set = new Set();
		for (const p of focus.path) {
			set.add(p);
			for (const c of p.children ?? []) {
				set.add(c);
			}
		}
		focus.each(n => {
			if (n.depth <= focus.depth + detail) {
				set.add(n);
			}
		});
		shown = [...set].sort((a, b) => a.depth - b.depth);
	}

	function computeLinks() {
		const agg = new Map();
		// A problem without red lines (a shallow module, a god class) shows its bubble's own links of
		// every kind but table reads, so type references count there even when they are off.
		const ownLinks = problemView && !violations.length;
		for (const e of edges) {
			if (!kindOn.get(e.k) && !(ownLinks && e.k !== 'db-read')) {
				continue;
			}
			const s = byId.get(e.s);
			const t = byId.get(e.t);
			if (!s.visible || !t.visible) {
				continue;
			}
			// A problem view draws its bad links, or, when it has none, only the links of its main bubble.
			if (problemView && (violations.length || !(isInside(s, problemMain) || isInside(t, problemMain)))) {
				continue;
			}
			const a = representative(s);
			const b = representative(t);
			if (a === b || isInside(a, b) || isInside(b, a)) {
				continue;
			}
			const key = `${a.data.id}>${b.data.id}|${e.k}`;
			let l = agg.get(key);
			if (!l) {
				l = { source: a, target: b, kind: e.k, links: 0, refs: 0, via: new Map() };
				agg.set(key, l);
			}
			l.links++;
			l.refs += e.n;
			for (const v of e.via ?? []) {
				l.via.set(v, (l.via.get(v) ?? 0) + 1);
			}
		}
		// The minimum only thins a busy map. With a few bubbles shown (Show only…), every line stays,
		// and a line between two classes always stays: it can only ever count one link.
		const all = [...agg.values()];
		links = all.length <= BUSY ? all : all.filter(l => l.links >= minLinks || (l.source.data.kind !== 'group' && l.target.data.kind !== 'group'));
		if (kindOn.get('violation')) {
			const vagg = new Map();
			for (const v of violations) {
				const s = byId.get(v.fromId);
				const t = byId.get(v.toId);
				if (!s || !t || !s.visible || !t.visible) {
					continue;
				}
				const a = representative(s);
				const b = representative(t);
				if (a === b || isInside(a, b) || isInside(b, a)) {
					continue;
				}
				const key = `${a.data.id}>${b.data.id}|violation`;
				const l = vagg.get(key) ?? { source: a, target: b, kind: 'violation', links: 0, refs: 0, via: new Map() };
				l.links++;
				l.via.set(v.rule, (l.via.get(v.rule) ?? 0) + 1);
				vagg.set(key, l);
			}
			links.push(...vagg.values());
		}
	}

	// ---- drawing ---------------------------------------------------------
	function fillOf(n) {
		if (colorBy === 'analysis') {
			const c = analysisClass.get(n.data.id);
			return c ? CLASS_COLORS[c] ?? 'var(--no-data)' : 'var(--no-data)';
		}
		return n.project ? `var(--project-${projectSlot(n.project)})` : 'transparent';
	}

	function isDrawnAsLeaf(n) {
		return !n.children || n.depth >= focus.depth + detail || !isInside(n, focus);
	}

	function render() {
		computeShown();
		computeLinks();

		const widthScale = d3.scaleSqrt([1, d3.max(links, l => l.links) ?? 1], [0.8, 7]);
		gEdges.selectAll('path.edge')
			.data(links, l => `${l.source.data.id}>${l.target.data.id}|${l.kind}`)
			.join('path')
			.attr('class', l => `edge ${l.kind}`)
			.style('stroke', l => `var(--edge-${l.kind})`)
			.attr('stroke-width', l => widthScale(l.links))
			.attr('marker-end', l => `url(#arrow-${l.kind})`)
			.classed('chosen', l => l === chosenLink);
		gEdgeHits.selectAll('path.edge-hit')
			.data(links, l => `${l.source.data.id}>${l.target.data.id}|${l.kind}`)
			.join('path')
			.attr('class', 'edge-hit')
			.on('mouseenter', (ev, l) => {
				gEdges.selectAll('path.edge').classed('hover', x => x === l);
				showEdgeTip(ev, l);
			})
			.on('mousemove', moveTip)
			.on('mouseleave', () => {
				gEdges.selectAll('path.edge').classed('hover', false);
				hideTip();
			})
			.on('click', (ev, l) => {
				ev.stopPropagation();
				hideTip();
				showLink(l);
			});

		gNodes.selectAll('circle.node')
			.data(shown.filter(n => n.depth > 0), n => n.data.id)
			.join('circle')
			.attr('class', n => `node ${isDrawnAsLeaf(n) ? 'leaf' : 'group'}${n.data.zone ? ` zone-${n.data.zone}` : ''}`)
			.classed('selected', n => n === selected)
			.classed('flagged', n => flagged.has(n.data.id))
			.style('fill', fillOf)
			.style('stroke', n => (colorBy === 'project' ? fillOf(n) : 'var(--text-secondary)'))
			.on('click', (ev, n) => {
				ev.stopPropagation();
				if (ev.ctrlKey || ev.metaKey || ev.shiftKey) {
					if (!picked.delete(n)) {
						picked.add(n);
					}
					renderOnly();
					return;
				}
				if (n === focus) {
					if (focus.parent) {
						zoom(focus.parent);
					}
					return;
				}
				select(n);
				if (n.children) {
					zoom(n);
				}
			})
			.on('contextmenu', (ev, n) => {
				ev.preventDefault();
				untrace();
				hideTip();
				hide([n.data.path]);
			})
			.on('mouseenter', (ev, n) => trace(ev, n))
			.on('mousemove', moveTip)
			.on('mouseleave', untrace);

		gZones.selectAll('circle.ai-hatch')
			.data(shown.filter(n => n.depth > 0 && n.data.zone === 'aiimpl'), n => n.data.id)
			.join('circle')
			.attr('class', 'ai-hatch');

		gLabels.selectAll('text.label')
			.data(shown.filter(n => n.depth > 0), n => n.data.id)
			.join('text')
			.attr('class', n => `label ${isDrawnAsLeaf(n) ? 'leaf' : 'group'}${n.data.zone ? ` zone-${n.data.zone}` : ''}`);

		renderCrumbs();
		renderLegend();
		layout(view);
	}

	function layout(v) {
		view = v;
		const k = Math.min(width, height) / v[2];
		const px = n => (n.x - v[0]) * k;
		const py = n => (n.y - v[1]) * k;

		gNodes.selectAll('circle.node')
			.attr('cx', px)
			.attr('cy', py)
			.attr('r', n => n.r * k);
		gZones.selectAll('circle.ai-hatch')
			.attr('cx', px)
			.attr('cy', py)
			.attr('r', n => n.r * k);

		gLabels.selectAll('text.label')
			.attr('x', px)
			.attr('y', n => (isDrawnAsLeaf(n) ? py(n) + 4 : py(n) - n.r * k + 15))
			.text(n => {
				const r = n.r * k;
				if (r < 16) {
					return '';
				}
				const max = Math.max(3, Math.floor((r * (isDrawnAsLeaf(n) ? 1.9 : 1.4)) / 6.5));
				const name = n.data.name + (ZONE_SUFFIX[n.data.zone] ?? '');
				return name.length > max ? name.slice(0, max - 1) + '…' : name;
			})
			.style('display', n => (!isDrawnAsLeaf(n) && n.r * k > Math.min(width, height) * 0.9 ? 'none' : null));

		const curve = l => {
			const x1 = px(l.source);
			const y1 = py(l.source);
			let x2 = px(l.target);
			let y2 = py(l.target);
			const dx = x2 - x1;
			const dy = y2 - y1;
			const dist = Math.hypot(dx, dy) || 1;
			const trim = Math.min(l.target.r * k, dist * 0.45);
			const cx = (x1 + x2) / 2 - dy * 0.18;
			const cy = (y1 + y2) / 2 + dx * 0.18;
			const tx = x2 - cx;
			const ty = y2 - cy;
			const tl = Math.hypot(tx, ty) || 1;
			x2 -= (tx / tl) * trim;
			y2 -= (ty / tl) * trim;
			return `M${x1},${y1}Q${cx},${cy} ${x2},${y2}`;
		};
		gEdges.selectAll('path.edge').attr('d', curve);
		gEdgeHits.selectAll('path.edge-hit').attr('d', curve);
	}

	// The view is [centre x, centre y, diameter shown] in pack units; d3.zoom's
	// transform is the same thing as a scale and a translation in screen units.
	function transformFor(v) {
		const k = Math.min(width, height) / v[2];
		return d3.zoomIdentity.translate(-v[0] * k, -v[1] * k).scale(k);
	}

	let animating = false;
	const zoomer = d3.zoom()
		.filter(ev => !ev.button && ev.type !== 'dblclick')
		.on('zoom', ev => {
			const t = ev.transform;
			const v = [-t.x / t.k, -t.y / t.k, Math.min(width, height) / t.k];
			if (!animating) {
				const next = focusFor(v);
				if (next !== focus) {
					focus = next;
					view = v;
					render();
					return;
				}
			}
			layout(v);
		})
		.on('start', () => svg.classed('dragging', true))
		.on('end', () => svg.classed('dragging', false));

	/// The deepest bubble under the middle of the screen that still fills most of it.
	/// Scrolling or dragging into a module makes it the focus, so its insides open up.
	function focusFor(v) {
		const k = Math.min(width, height) / v[2];
		const big = 0.4 * Math.min(width, height);
		let n = root;
		for (;;) {
			const next = (n.children ?? []).find(c => Math.hypot(c.x - v[0], c.y - v[1]) < c.r && c.r * k >= big);
			if (!next) {
				return n;
			}
			n = next;
		}
	}

	function zoom(target) {
		focus = target;
		render();
		animating = true;
		svg.transition()
			.duration(650)
			.call(zoomer.transform, transformFor([focus.x, focus.y, focus.r * 2.05]))
			.on('end interrupt', () => {
				animating = false;
			});
	}

	function resize() {
		const box = svg.node().getBoundingClientRect();
		width = box.width;
		height = box.height;
		svg.attr('viewBox', [-width / 2, -height / 2, width, height]);
		const k = Math.min(width, height);
		zoomer.scaleExtent([k / (root.r * 4), k / 2]);
		animating = true;
		svg.call(zoomer.transform, transformFor(view));
		animating = false;
	}

	// ---- hover -----------------------------------------------------------
	function trace(ev, n) {
		const lit = new Set([n]);
		gEdges.selectAll('path.edge').classed('lit', l => {
			const on = l.source === n || l.target === n || isInside(l.source, n) || isInside(l.target, n);
			if (on) {
				lit.add(l.source);
				lit.add(l.target);
			}
			return on;
		});
		gNodes.selectAll('circle.node').classed('lit', c => lit.has(c) || isInside(c, n) || isInside(n, c));
		svg.classed('tracing', true);
		const d = n.data;
		const parts = [`<div class="title">${esc(d.name)}</div><div class="muted">${esc(d.path)}</div>`];
		parts.push(`<div>${d.kind === 'group' ? `${n.leaves().length} items · ` : `${esc(d.kind)} · `}${fmt(n.value)} lines</div>`);
		const verdict = analysisInfo.get(d.id);
		if (verdict) {
			parts.push(`<div><b>${esc(verdict.cls)}</b> · ${esc(verdict.text)}</div>`);
		}
		const outN = links.filter(l => l.source === n).length;
		const inN = links.filter(l => l.target === n).length;
		parts.push(`<div class="muted">${outN} outgoing · ${inN} incoming lines at this zoom</div>`);
		tooltip.innerHTML = parts.join('');
		tooltip.hidden = false;
		moveTip(ev);
	}

	function untrace() {
		svg.classed('tracing', false);
		gEdges.selectAll('path.edge').classed('lit', false);
		gNodes.selectAll('circle.node').classed('lit', false);
		hideTip();
	}

	function showEdgeTip(ev, l) {
		const label = KINDS.find(k => k.key === l.kind).label;
		const via = [...l.via.entries()].sort((a, b) => b[1] - a[1]).slice(0, 8);
		tooltip.innerHTML = `<div class="title">${esc(l.source.data.name)} → ${esc(l.target.data.name)}</div>`
			+ `<div class="muted">${esc(label)}</div>`
			+ `<div>${fmt(l.links)} link${l.links === 1 ? '' : 's'} between items${l.kind === 'ref' ? ` · ${fmt(l.refs)} references` : ''}</div>`
			+ (via.length ? `<div class="muted">${via.map(([v]) => esc(v)).join('<br>')}</div>` : '')
			+ `<div class="muted">Click the line to see each use, with file and line.</div>`;
		tooltip.hidden = false;
		moveTip(ev);
	}

	function moveTip(ev) {
		const box = document.getElementById('stage').getBoundingClientRect();
		let x = ev.clientX - box.left + 14;
		let y = ev.clientY - box.top + 14;
		if (x + 360 > box.width) {
			x -= 380;
		}
		if (y + tooltip.offsetHeight > box.height) {
			y -= tooltip.offsetHeight + 28;
		}
		tooltip.style.left = `${x}px`;
		tooltip.style.top = `${y}px`;
	}

	function hideTip() {
		tooltip.hidden = true;
	}

	// ---- panel -----------------------------------------------------------
	function renderCrumbs() {
		const nav = document.getElementById('crumbs');
		nav.replaceChildren();
		focus.path.forEach((n, i) => {
			if (i > 0) {
				const sep = document.createElement('span');
				sep.textContent = '›';
				nav.append(sep);
			}
			const b = document.createElement('button');
			b.textContent = n.depth === 1 ? PROJECTS[n.data.name] ?? n.data.name : n.data.name;
			b.onclick = () => zoom(n);
			nav.append(b);
		});
	}

	const ZONE_SUFFIX = { module: ' · AI contract', contract: ' · people', aiimpl: ' · AI' };

	function renderLegend() {
		const el = document.getElementById('legend');
		const items = [];
		if (hasContracts) {
			items.push('<div class="item"><span class="swatch zone-module"></span>AI-contracted module</div>');
			items.push('<div class="item"><span class="swatch zone-contract"></span>Contract: people change it</div>');
			items.push('<div class="item"><span class="swatch zone-aiimpl"></span>AiImpl: agents may change it</div>');
		}
		if (colorBy === 'project') {
			for (const [key, label] of Object.entries(PROJECTS)) {
				if (!root.children?.some(c => c.data.name === key)) {
					continue;
				}
				items.push(`<div class="item"><span class="swatch" style="background:var(--project-${projectSlot(key)})"></span>${esc(label)}</div>`);
			}
		} else {
			const used = new Set(analysisClass.values());
			items.push('<div>Last analysis</div>');
			for (const [key, color] of Object.entries(CLASS_COLORS)) {
				if (used.has(key)) {
					items.push(`<div class="item"><span class="swatch" style="background:${color}"></span>${key}</div>`);
				}
			}
			if (used.size === 0) {
				items.push('<div class="muted">Run an analysis to colour its modules and classes.</div>');
			}
		}
		el.innerHTML = items.join('');
	}

	function renderKinds() {
		const fs = document.getElementById('edge-kinds');
		for (const k of KINDS) {
			const label = document.createElement('label');
			const input = document.createElement('input');
			input.type = 'checkbox';
			input.checked = kindOn.get(k.key);
			input.onchange = () => {
				kindOn.set(k.key, input.checked);
				saveSettings();
				render();
				renderDetails();
			};
			const style = k.key === 'db-read' || k.key === 'violation' ? 'dashed' : 'solid';
			label.append(input);
			label.insertAdjacentHTML('beforeend', `<span class="line" style="border-top-color:var(--edge-${k.key});border-top-style:${style}"></span>${k.label}<span class="count" id="count-${k.key}">${fmt(kindCounts.get(k.key) ?? 0)}</span>`);
			fs.append(label);
		}
	}

	function select(n) {
		selected = n;
		gNodes.selectAll('circle.node').classed('selected', c => c === selected);
		renderDetails();
	}

	/// Connections of the selected node to everything outside it, grouped at the
	/// level nearest to it: siblings close by, whole modules further away.
	function connectionsOf(n) {
		const out = new Map();
		const inc = new Map();
		const near = m => {
			let lca = 0;
			while (lca < n.depth && m.path[lca + 1] === n.path[lca + 1]) {
				lca++;
			}
			return m.path[Math.min(m.depth, Math.max(lca + 1, 2))];
		};
		for (const e of edges) {
			if (!kindOn.get(e.k)) {
				continue;
			}
			const s = byId.get(e.s);
			const t = byId.get(e.t);
			if (!s.visible || !t.visible) {
				continue;
			}
			const sIn = isInside(s, n);
			const tIn = isInside(t, n);
			if (sIn === tIn) {
				continue;
			}
			const map = sIn ? out : inc;
			const other = near(sIn ? t : s);
			const key = other.data.id;
			const row = map.get(key) ?? { node: other, links: 0, kinds: new Set() };
			row.links++;
			row.kinds.add(e.k);
			map.set(key, row);
		}
		const sort = m => [...m.values()].sort((a, b) => b.links - a.links);
		return { out: sort(out), inc: sort(inc) };
	}

	function renderDetails() {
		const el = document.getElementById('details');
		if (!selected) {
			el.innerHTML = '<p class="muted">Click a bubble to see what it uses and what uses it.</p>';
			return;
		}
		const n = selected;
		const d = n.data;
		const { out, inc } = connectionsOf(n);
		el.innerHTML = `<h2>${esc(d.name)}</h2>
			<div class="muted">${esc(d.path || window.ARCH_GRAPH.name)}</div>
			<dl class="stats">
				<dt>Kind</dt><dd>${esc(d.kind)}${d.detail ? ` · ${esc(d.detail)}` : ''}</dd>
				${d.file ? `<dt>File</dt><dd>${esc(d.file)}</dd>` : ''}
				<dt>Lines</dt><dd>${fmt(n.value)}${n.children ? ` in ${fmt(n.leaves().length)} items` : ''}</dd>
				${analysisInfo.get(d.id) ? `<dt>Analysis</dt><dd><b>${esc(analysisInfo.get(d.id).cls)}</b>: ${esc(analysisInfo.get(d.id).text)}</dd>` : ''}
			</dl>
			${n.depth > 0 ? `<div class="actions"><button id="scope-this">Analyze</button><button id="hide-this">Hide</button><button id="hide-others">Hide everything else</button></div>` : ''}
			<h2>Uses (${out.length})</h2><div class="link-list" id="uses"></div>
			<h2>Used by (${inc.length})</h2><div class="link-list" id="used-by"></div>`;
		fillLinks(document.getElementById('uses'), out);
		fillLinks(document.getElementById('used-by'), inc);
		if (n.depth > 0) {
			document.getElementById('hide-this').onclick = () => hide([d.path]);
			document.getElementById('scope-this').onclick = () => setScope([d.path], true);
			document.getElementById('hide-others').onclick = () => hideAllBut(n);
		}
	}

	document.getElementById('only').addEventListener('keydown', e => {
		if (e.key !== 'Enter') {
			return;
		}
		const terms = e.target.value.split(',').map(s => s.trim()).filter(Boolean);
		const found = [];
		const missing = [];
		for (const term of terms) {
			const hits = findByTerm(term);
			(hits.length ? found : missing).push(...(hits.length ? hits : [term]));
		}
		document.getElementById('only-msg').textContent = missing.length ? `Not found: ${missing.join(', ')}` : '';
		if (found.length) {
			showOnly(found);
		}
	});
	document.getElementById('only-picked').onclick = () => showOnly([...picked]);

	function renderHidden() {
		const el = document.getElementById('hidden');
		el.replaceChildren();
		if (hidden.size === 0) {
			el.innerHTML = '<p class="muted">Right-click a bubble, or use Hide on the selected one, to take it off the map. U puts it back.</p>';
			return;
		}
		const head = document.createElement('div');
		head.className = 'hidden-head';
		head.innerHTML = `<span>Hidden (${hidden.size})</span>`;
		const all = document.createElement('button');
		all.textContent = 'Show all';
		all.onclick = () => unhide([...hidden]);
		head.append(all);
		el.append(head);
		const list = document.createElement('div');
		list.className = 'hidden-list';
		el.append(list);
		for (const path of [...hidden].sort()) {
			const row = document.createElement('div');
			row.className = 'hidden-row';
			row.innerHTML = `<span title="${esc(path)}">${esc(path)}${byPath.has(path) ? '' : ' <span class="muted">(gone)</span>'}</span>`;
			const show = document.createElement('button');
			show.textContent = 'Show';
			show.onclick = () => unhide([path]);
			row.append(show);
			list.append(row);
		}
	}

	function fillLinks(el, rows) {
		for (const row of rows.slice(0, 25)) {
			const b = document.createElement('button');
			b.innerHTML = `<span>${esc(row.node.data.path)}</span><span class="n">${fmt(row.links)} · ${[...row.kinds].join(', ')}</span>`;
			b.onclick = () => reveal(row.node);
			el.append(b);
		}
		if (rows.length > 25) {
			el.insertAdjacentHTML('beforeend', `<span class="muted">and ${rows.length - 25} more</span>`);
		}
	}

	function reveal(n) {
		const target = n.children ? n : n.parent;
		select(n);
		zoom(target);
	}

	function flag(ids) {
		ids = ids.filter(id => byId.get(id).visible);
		flagged = new Set(ids);
		if (ids.length === 0) {
			render();
			return;
		}
		const ns = ids.map(id => byId.get(id));
		let common = ns[0].path;
		for (const n of ns) {
			let i = 0;
			while (i < common.length && i < n.path.length && common[i] === n.path[i]) {
				i++;
			}
			common = common.slice(0, i);
		}
		let target = common[common.length - 1];
		if (!target.children) {
			target = target.parent;
		}
		const needed = d3.max(ns, n => n.depth) - target.depth;
		if (needed > detail) {
			detail = Math.min(4, needed);
			syncControls();
		}
		zoom(target);
	}

	// ---- search ----------------------------------------------------------
	const searchIndex = root.descendants().filter(n => n.depth > 0);
	function renderSearch(q) {
		const el = document.getElementById('search-results');
		el.replaceChildren();
		const term = q.trim().toLowerCase();
		if (term.length < 2) {
			return;
		}
		const hits = searchIndex
			.filter(n => n.visible && n.data.name.toLowerCase().includes(term))
			.sort((a, b) => (a.data.name.toLowerCase().startsWith(term) ? 0 : 1) - (b.data.name.toLowerCase().startsWith(term) ? 0 : 1) || b.value - a.value)
			.slice(0, 12);
		for (const n of hits) {
			const b = document.createElement('button');
			b.innerHTML = `${esc(n.data.name)} <span class="muted">${esc(n.data.path)}</span>`;
			b.onclick = () => {
				reveal(n);
				el.replaceChildren();
			};
			el.append(b);
		}
	}

	// ---- controls --------------------------------------------------------
	function syncControls() {
		document.getElementById('detail').value = detail;
		document.getElementById('detail-out').textContent = ['', 'shallow', 'normal', 'deep', 'deepest'][detail];
		document.getElementById('min-links').value = minLinks;
		document.getElementById('min-links-out').textContent = minLinks === 1 ? 'show all' : `${minLinks} links`;
	}

	document.getElementById('detail').oninput = e => {
		detail = Number(e.target.value);
		saveSettings();
		syncControls();
		render();
	};
	document.getElementById('min-links').oninput = e => {
		minLinks = Number(e.target.value);
		saveSettings();
		syncControls();
		render();
	};
	document.getElementById('color-by').onchange = e => {
		colorBy = e.target.value;
		saveSettings();
		render();
	};
	document.getElementById('search').oninput = e => renderSearch(e.target.value);
	svg.on('click', () => focus.parent && zoom(focus.parent));
	// ---- shortcuts ---------------------------------------------------------
	// Keys do nothing while you type in a field (sliders and checkboxes don't count).
	// ? shows the list of them (#shortcuts): keep it in step with this handler.
	const shortcuts = document.getElementById('shortcuts');
	const showShortcuts = open => {
		shortcuts.hidden = !open;
	};
	const typing = el => el.closest?.('textarea, select, [contenteditable], input:not([type="range"], [type="checkbox"], [type="radio"], [type="button"])');
	document.getElementById('hint').onclick = () => showShortcuts(true);
	document.getElementById('shortcuts-close').onclick = () => showShortcuts(false);
	shortcuts.onclick = e => {
		if (e.target === shortcuts) {
			showShortcuts(false);
		}
	};
	window.addEventListener('keydown', e => {
		if (typing(e.target) || e.ctrlKey || e.metaKey || e.altKey) {
			return;
		}
		if (e.key === 'Escape' && !shortcuts.hidden) {
			showShortcuts(false);
		} else if (e.key === '?') {
			e.preventDefault();
			showShortcuts(shortcuts.hidden);
		} else if (e.key === 'Escape' && focus.parent) {
			zoom(focus.parent);
		} else if (e.key === 'Escape' && problemView) {
			leaveProblem();
		} else if (e.shiftKey) {
			return;
		} else if (e.key.toLowerCase() === 'u') {
			e.preventDefault();
			undo();
		} else if (e.key === '9') {
			e.preventDefault();
			detail = 4;
			saveSettings();
			syncControls();
			render();
		}
	});
	window.addEventListener('resize', resize);
	svg.call(zoomer);

	// ---- analysis -----------------------------------------------------------
	// Scope, rules and Run talk to the arch-map server (pnpm serve). The static page
	// shows the map only.
	const server = !!window.ARCH_SERVER;
	let scope = [];
	let lastResult = null;
	let lastAi = null;
	let lastProblems = null;
	let resultsTab = 'problems';
	let lastLink = null;
	let chosenLink = null;

	function setScope(paths, run) {
		scope = [...new Set(paths)];
		renderScope();
		if (run) {
			runAnalysis();
		}
	}

	function renderScope() {
		const el = document.getElementById('scope');
		el.replaceChildren();
		if (scope.length === 0) {
			el.innerHTML = '<span class="muted">No scope yet: select a bubble and press Analyze, Ctrl-click several and press Use picked, or write <code>scope:</code> in the rules.</span>';
			return;
		}
		for (const path of scope) {
			const chip = document.createElement('span');
			chip.className = 'chip';
			chip.textContent = path;
			const x = document.createElement('button');
			x.textContent = '×';
			x.title = 'Remove from scope';
			x.onclick = () => setScope(scope.filter(p => p !== path));
			chip.append(x);
			el.append(chip);
		}
	}

	async function api(path, options) {
		const response = await fetch(path, options);
		const text = await response.text();
		let body;
		try {
			body = text ? JSON.parse(text) : null;
		} catch {
			body = text;
		}
		if (!response.ok) {
			throw new Error(body?.error ?? `${response.status} ${response.statusText}`);
		}
		return body;
	}

	const RULES_TEMPLATE = `# Rules for one part of the code. Run checks them; failures show where and why.
scope: Shop.Domain/Orders
rules:
  - must-not-depend-on: [Shop.Domain/Billing]
    why: Billing reads orders, never the other way round.
  - entry-points-only: ["*Handler", "*Request", "*Response", "*Event"]
  - tables-written-only-here: [Order*]
  - no-two-way-dependencies: true
  - min-depth: 100
  - class-limits: { wmc: 60, lcom4: 2, method-complexity: 15, parameters: 6 }
  # - ai: Order totals are computed in one place.
`;

	async function loadRulesList(select) {
		const sel = document.getElementById('rules-file');
		const names = server ? await api('/api/rules') : [];
		sel.innerHTML = '<option value="">(no rules file)</option>' + names.map(n => `<option>${esc(n)}</option>`).join('');
		if (select) {
			sel.value = select;
		}
	}

	async function loadRules(name) {
		const box = document.getElementById('rules');
		box.value = name ? await api(`/api/rules/${name}`) : '';
		const m = box.value.match(/^scope:\s*(.+)$/m);
		if (m) {
			const list = m[1].trim().replace(/^\[|\]$/g, '').split(',').map(s => s.trim().replace(/^["']|["']$/g, '')).filter(Boolean);
			setScope(list);
		}
	}

	function status(text, error) {
		const el = document.getElementById('run-status');
		el.textContent = text;
		el.classList.toggle('error', !!error);
	}

	async function runAnalysis() {
		if (!server) {
			return;
		}
		status('Running…');
		try {
			lastResult = await api('/api/analyze', {
				method: 'POST',
				headers: { 'content-type': 'application/json' },
				body: JSON.stringify({ scope, rules: document.getElementById('rules').value }),
			});
		} catch (e) {
			status(e.message, true);
			return;
		}
		lastAi = null;
		if (scope.length === 0) {
			setScope(lastResult.scope);
		}
		const failed = lastResult.rules.filter(r => !r.passed).length;
		status(`${lastResult.units.length} modules, ${lastResult.classes.length} classes${lastResult.rules.length ? `, ${failed} of ${lastResult.rules.length} rules failed` : ''}.`);
		applyResult();
		resultsTab = lastResult.rules.length ? 'rules' : 'modules';
		renderResults();
	}

	async function askAi() {
		if (!lastResult) {
			await runAnalysis();
		}
		if (!lastResult) {
			return;
		}
		status('Asking Claude to read the code (a minute or two)…');
		document.getElementById('ask-ai').disabled = true;
		try {
			lastAi = await api('/api/ai', {
				method: 'POST',
				headers: { 'content-type': 'application/json' },
				body: JSON.stringify({ scope, rules: document.getElementById('rules').value }),
			});
			status(lastAi.error ? lastAi.error : 'AI review done.', !!lastAi.error);
		} catch (e) {
			status(e.message, true);
		}
		document.getElementById('ask-ai').disabled = false;
		resultsTab = 'ai';
		renderResults();
	}

	/// Colours, tooltips and red edges on the map from the last result.
	function applyResult() {
		analysisClass = new Map();
		analysisInfo = new Map();
		for (const c of lastResult.classes) {
			analysisClass.set(c.id, c.class);
			analysisInfo.set(c.id, { cls: c.class, text: c.flags.length ? c.flags.join('; ') : `complexity ${c.wmc}, ${c.methods} methods` });
		}
		for (const u of lastResult.units) {
			analysisClass.set(u.id, u.class);
			analysisInfo.set(u.id, { cls: `${u.class} module`, text: u.why });
		}
		violations = [...contractBreaks, ...lastResult.rules.flatMap(r => r.violations.filter(v => v.fromId != null && v.toId != null).map(v => ({ ...v, rule: r.name })))];
		const count = document.getElementById('count-violation');
		if (count) {
			count.textContent = fmt(violations.length);
		}
		colorBy = 'analysis';
		document.getElementById('color-by').value = 'analysis';
		render();
		renderDetails();
	}

	function renderResults() {
		const el = document.getElementById('results');
		const wasHidden = el.hidden;
		el.hidden = !lastResult && !problemView && !lastLink;
		if (wasHidden !== el.hidden) {
			requestAnimationFrame(resize);
		}
		if (el.hidden) {
			return;
		}
		const r = lastResult;
		const tabs = problemView ? [['problem', 'Problem']] : [];
		if (lastLink) {
			tabs.push(['link', 'Line']);
		}
		if (r) {
			const failed = r.rules.filter(x => !x.passed).length;
			const flagged = r.classes.filter(c => c.flags.length).length;
			tabs.push(
				['rules', `Rules ${r.rules.length ? `(${failed} failed)` : ''}`],
				['modules', `Modules (${r.units.length})`],
				['classes', `Classes (${flagged} flagged)`],
				['ai', 'AI review'],
			);
		}
		if (!tabs.some(t => t[0] === resultsTab)) {
			resultsTab = tabs[0][0];
		}
		document.getElementById('results-tabs').innerHTML = tabs.map(([k, label]) => `<button data-tab="${k}" class="${k === resultsTab ? 'on' : ''}">${esc(label)}</button>`).join('');
		for (const b of document.querySelectorAll('#results-tabs button')) {
			b.onclick = () => {
				resultsTab = b.dataset.tab;
				renderResults();
			};
		}
		const body = document.getElementById('results-body');
		body.innerHTML = r && resultsTab !== 'problems' && r.errors.length ? `<div class="errors">${r.errors.map(e => `<div>${esc(e)}</div>`).join('')}</div>` : '';
		({ link: renderLink, problem: renderProblem, rules: renderRules, modules: renderModules, classes: renderClasses, ai: renderAi })[resultsTab](body);
	}

	/// The click on a line: every use behind it, with file and line, from the server's scan.
	async function showLink(l) {
		chosenLink = l;
		gEdges.selectAll('path.edge').classed('chosen', x => x === l);
		const label = KINDS.find(k => k.key === l.kind).label;
		lastLink = { line: l, label, detail: null, error: null };
		resultsTab = 'link';
		if (l.kind === 'violation') {
			// A problem's own lines, or else the AI contract breaks behind this line.
			const from = problemView ? [problemView] : (lastProblems?.problems ?? []).filter(p => p.kind === 'ai-contract');
			const places = from.flatMap(p => p.places).filter(x => x.fromId != null && x.toId != null && isInside(byId.get(x.fromId), l.source) && isInside(byId.get(x.toId), l.target));
			if (problemView || places.length) {
				lastLink.detail = { total: places.length, items: [], meaning: problemView ? problemView.title : 'Breaks an AI contract. The build fails on these.', places };
				renderResults();
				return;
			}
		}
		renderResults();
		if (!server) {
			lastLink.error = 'Start the page with `pnpm serve` to see each use with file and line.';
			renderResults();
			return;
		}
		try {
			lastLink.detail = await api(`/api/link?from=${l.source.data.id}&to=${l.target.data.id}&kind=${encodeURIComponent(l.kind)}`);
		} catch (e) {
			lastLink.error = e.message;
		}
		if (lastLink?.line === l) {
			renderResults();
		}
	}

	function renderLink(el) {
		const { line: l, label, detail, error } = lastLink;
		const head = `<div class="link-head"><b>${esc(l.source.data.path)}</b> → <b>${esc(l.target.data.path)}</b>`
			+ `<div class="muted">${esc(label)}${detail ? ` · ${fmt(detail.places ? detail.places.length : detail.items.filter(i => byPath.get(i.from)?.visible !== false && byPath.get(i.to)?.visible !== false).length)} use(s)` : ''}</div>`
			+ (detail?.meaning ? `<div>${esc(detail.meaning)}</div>` : '') + '</div>';
		if (error) {
			el.insertAdjacentHTML('beforeend', head + `<div class="errors">${esc(error)}</div>`);
			return;
		}
		if (!detail) {
			el.insertAdjacentHTML('beforeend', head + '<div class="muted">Loading…</div>');
			return;
		}
		// Group by the pair of classes, so a module-to-module line reads as a list of class pairs.
		if (detail.places) {
			el.insertAdjacentHTML('beforeend', head + placesHtml(detail.places));
			return;
		}
		// The server does not know what is hidden, so hidden classes drop out here.
		const shownItems = detail.items.filter(i => byPath.get(i.from)?.visible !== false && byPath.get(i.to)?.visible !== false);
		const groups = d3.groups(shownItems, i => `${i.from} → ${i.to}`);
		const rows = groups.map(([pair, items]) => `<details class="link-pair" ${groups.length <= 6 ? 'open' : ''}>`
			+ `<summary>${esc(pair)} <span class="n">${items.length}</span></summary>`
			+ items.map(i => `<div class="link-use"><div>${esc(i.what)}${i.file ? ` <span class="at">${esc(i.file)}:${i.line}</span>` : ''}</div>`
				+ (i.code ? `<code>${esc(i.code.trim().slice(0, 240))}</code>` : '') + '</div>').join('')
			+ '</details>').join('');
		const more = detail.total > detail.items.length ? `<div class="muted">Showing ${detail.items.length} of ${fmt(detail.total)}.</div>` : '';
		el.insertAdjacentHTML('beforeend', head + (rows || '<div class="muted">No uses found.</div>') + more);
	}

	function nodeButton(id, label) {
		return `<button class="go" data-id="${id}">${esc(label)}</button>`;
	}

	function wireGo(el) {
		for (const b of el.querySelectorAll('button.go')) {
			b.onclick = () => {
				const n = byId.get(Number(b.dataset.id));
				if (n && n.visible) {
					reveal(n);
				}
			};
		}
	}

	function at(e) {
		return e ? `<code>${esc(e.file)}:${e.line}</code>` : '';
	}

	function renderRules(el) {
		const r = lastResult;
		if (r.rules.length === 0 && r.aiRules.length === 0) {
			el.insertAdjacentHTML('beforeend', '<p class="muted">No rules in this run. Write some in the Rules box (or pick a rules file) and press Run.</p>');
			return;
		}
		for (const rule of r.rules) {
			const div = document.createElement('div');
			div.className = `rule ${rule.passed ? 'pass' : 'fail'}`;
			div.innerHTML = `<div class="rule-head"><span class="mark">${rule.passed ? '✓' : '✗'}</span><span>${esc(rule.summary)}</span></div>
				${!rule.passed && rule.why ? `<div class="why">Why this rule: ${esc(rule.why)}</div>` : ''}
				${rule.violations.length ? `<details ${rule.passed ? '' : 'open'}><summary>${rule.violations.length} place${rule.violations.length === 1 ? '' : 's'}${rule.violations.length >= 25 ? ' (first 25)' : ''}</summary><ul>${rule.violations.map(v => `<li>${v.fromId != null || v.toId != null ? nodeButton(v.fromId ?? v.toId, '◎') : ''} ${esc(v.text)}</li>`).join('')}</ul></details>` : ''}`;
			el.append(div);
		}
		for (const ai of r.aiRules) {
			const verdict = lastAi?.aiRules?.find(x => x.rule === ai);
			el.insertAdjacentHTML('beforeend', `<div class="rule ${verdict ? (verdict.passed ? 'pass' : 'fail') : 'ai'}"><div class="rule-head"><span class="mark">${verdict ? (verdict.passed ? '✓' : '✗') : 'AI'}</span><span>${esc(ai)}</span></div><div class="why">${verdict ? esc(verdict.reason) : 'Checked by the AI pass: press Ask AI.'}</div></div>`);
		}
		wireGo(el);
	}

	function renderModules(el) {
		const units = lastResult.units;
		if (units.length === 0) {
			el.insertAdjacentHTML('beforeend', '<p class="muted">The scope is a single class: see Classes.</p>');
			return;
		}
		const wrap = document.createElement('div');
		wrap.className = 'modules';
		wrap.append(scatter(units));
		const table = document.createElement('div');
		table.className = 'table-wrap';
		table.innerHTML = `<table><thead><tr><th>Module</th><th>Class</th><th title="Lines per entry point outside code uses">Depth</th><th>Lines</th><th title="Entry points outside code uses">Entry points</th><th title="Modules that use it">Used by</th><th title="Modules it uses that also use it">Two-way</th></tr></thead><tbody>${units.map(u => `<tr title="${esc(u.why)}"><td>${nodeButton(u.id, u.path)}</td><td><span class="badge" style="background:${CLASS_COLORS[u.class]}">${esc(u.class)}</span></td><td class="n">${u.depth ?? '–'}</td><td class="n">${fmt(u.lines)}</td><td class="n">${u.interface}</td><td class="n">${u.usedBy.length}</td><td class="n">${u.twoWay.length || ''}</td></tr>`).join('')}</tbody></table>
			<p class="muted">Depth = lines ÷ entry points outside code uses (each method or constructor, each type's data shape once). Deep is ${'100'}+, shallow under 40. Hover a row for the reason.</p>`;
		wrap.append(table);
		el.append(wrap);
		wireGo(el);
	}

	/// Implementation size against interface size: above the upper line is deep, below the lower one shallow.
	function scatter(units) {
		const W = 340;
		const H = 260;
		const m = { l: 44, r: 10, t: 10, b: 34 };
		const pts = units.filter(u => u.interface > 0);
		const x = d3.scaleLog([1, Math.max(10, d3.max(pts, u => u.interface) * 1.3)], [m.l, W - m.r]).clamp(true);
		const y = d3.scaleLog([Math.max(10, d3.min(pts, u => u.lines) / 1.5), Math.max(100, d3.max(pts, u => u.lines) * 1.3)], [H - m.b, m.t]).clamp(true);
		const s = d3.create('svg').attr('class', 'scatter').attr('viewBox', [0, 0, W, H]).attr('width', W).attr('height', H);
		s.append('g').attr('transform', `translate(0,${H - m.b})`).call(d3.axisBottom(x).ticks(4, '~s'));
		s.append('g').attr('transform', `translate(${m.l},0)`).call(d3.axisLeft(y).ticks(4, '~s'));
		s.append('text').attr('x', W - m.r).attr('y', H - 4).attr('text-anchor', 'end').attr('class', 'axis-label').text('entry points used from outside');
		s.append('text').attr('x', 4).attr('y', m.t + 2).attr('class', 'axis-label').attr('dominant-baseline', 'hanging').attr('transform', `rotate(-90 4 ${m.t + 2}) translate(-${H - m.b - m.t} 0)`).text('lines');
		// Lines of equal depth (lines = depth × entry points), cut to the plot so each label sits where its line ends.
		const [x0, x1] = x.domain();
		const [y0, y1] = y.domain();
		for (const [depth, label] of [[100, 'deep 100+'], [40, 'shallow under 40']]) {
			const start = Math.max(x0, y0 / depth);
			const end = Math.min(x1, y1 / depth);
			if (start >= end) {
				continue;
			}
			s.append('line').attr('class', 'guide').attr('x1', x(start)).attr('y1', y(start * depth)).attr('x2', x(end)).attr('y2', y(end * depth));
			s.append('text').attr('class', 'guide-label').attr('x', x(end) - 3).attr('y', y(end * depth) + (end < x1 ? 12 : -4)).attr('text-anchor', 'end').text(label);
		}
		const tip = document.getElementById('tooltip');
		s.append('g').selectAll('circle').data(pts).join('circle')
			.attr('cx', u => x(u.interface)).attr('cy', u => y(u.lines)).attr('r', 6)
			.attr('fill', u => CLASS_COLORS[u.class]).attr('stroke', 'var(--surface-1)').attr('stroke-width', 2)
			.style('cursor', 'pointer')
			.on('mouseenter', (ev, u) => {
				tip.innerHTML = `<div class="title">${esc(u.path)}</div><div><b>${esc(u.class)}</b> · depth ${u.depth}</div><div class="muted">${esc(u.why)}</div>`;
				tip.hidden = false;
				moveTip(ev);
			})
			.on('mousemove', moveTip)
			.on('mouseleave', hideTip)
			.on('click', (ev, u) => reveal(byId.get(u.id)));
		s.append('g').selectAll('text').data(pts.length <= 14 ? pts : pts.filter(u => u.class !== 'medium')).join('text')
			.attr('class', 'point-label').attr('x', u => x(u.interface) + 8).attr('y', u => y(u.lines) + 4)
			.text(u => u.path.split('/').pop());
		return s.node();
	}

	function renderClasses(el) {
		const all = lastResult.classes;
		const showAll = el.dataset.all === '1';
		const rows = showAll ? all : all.filter(c => c.flags.length);
		const table = document.createElement('div');
		table.className = 'table-wrap';
		table.innerHTML = `<p><label><input type="checkbox" id="classes-all" ${showAll ? 'checked' : ''}> Show all ${all.length} classes, not only the ${all.filter(c => c.flags.length).length} flagged</label></p>
			<table><thead><tr><th>Class</th><th>Finding</th><th title="Weighted methods per class: total cyclomatic complexity">WMC</th><th title="Groups of methods that share no state; 1 is cohesive">LCOM4</th><th title="Types of this repo it uses">Uses</th><th title="Types that use it">Used by</th><th title="Highest complexity of one method">Max cx</th><th>Params</th><th>Lines</th></tr></thead>
			<tbody>${rows.slice(0, 400).map(c => `<tr title="${esc(c.flags.join('; '))}"><td>${nodeButton(c.id, c.name)}</td><td><span class="badge" style="background:${CLASS_COLORS[c.class] ?? 'var(--no-data)'}">${esc(c.class)}</span>${c.flags.length > 1 ? ` <span class="muted">+${c.flags.length - 1}</span>` : ''}</td><td class="n">${c.wmc}</td><td class="n">${c.lcom4 ?? ''}</td><td class="n">${c.uses}</td><td class="n">${c.usedBy}</td><td class="n" title="${esc(c.mostComplex ?? '')}">${c.maxComplexity}</td><td class="n">${c.maxParameters}</td><td class="n">${fmt(c.lines)}</td></tr>`).join('')}</tbody></table>
			<p class="muted">Flags: god class (WMC 50+, 300+ lines, and LCOM4 3+ or uses 20+ types) · low cohesion (LCOM4 3+) · helper bag (static, 10+ methods, used from 3+ places) · complex method (15+) · long parameter list (7+) · deep inheritance (4+).</p>`;
		el.append(table);
		document.getElementById('classes-all').onchange = e => {
			el.dataset.all = e.target.checked ? '1' : '0';
			el.replaceChildren();
			renderClasses(el);
		};
		wireGo(el);
	}

	function renderAi(el) {
		if (!lastAi) {
			el.insertAdjacentHTML('beforeend', `<p>The AI pass asks Claude Code to read the code behind each failed rule, shallow module and flagged class, and to say whether it is a real <b>problem</b>, <b>accepted</b>, a <b>false-positive</b> or <b>unsure</b>, citing file:line. It also checks <code>ai:</code> rules. It runs read-only and the tool caches its answers.</p><p><button id="ai-go" class="primary">Ask AI</button></p>`);
			document.getElementById('ai-go').onclick = askAi;
			return;
		}
		if (lastAi.error) {
			el.insertAdjacentHTML('beforeend', `<p class="error">${esc(lastAi.error)}</p>${lastAi.detail ? `<pre>${esc(lastAi.detail)}</pre>` : ''}`);
			return;
		}
		el.insertAdjacentHTML('beforeend', '<p class="muted">A first opinion: check the cited code before you act on it.</p>');
		for (const f of lastAi.findings ?? []) {
			const div = document.createElement('div');
			div.className = `rule ${f.verdict === 'problem' ? 'fail' : f.verdict === 'unsure' ? 'ai' : 'pass'}`;
			div.innerHTML = `<div class="rule-head"><span class="badge">${esc(f.verdict)}</span><span>${esc(f.id)}</span><span class="muted">${esc(f.confidence ?? '')}</span></div><div class="why">${esc(f.reason)}</div>${f.fix ? `<div class="why"><b>Fix:</b> ${esc(f.fix)}</div>` : ''}`;
			el.append(div);
		}
	}

	// ---- problems -------------------------------------------------------------
	const KIND_LABELS = {
		'ai-contract': ['Breaks an AI contract', 'AI-owned code reaches outside its contract, or other code reaches into it. The build fails on these.'],
		'foreign-table-write': ['Writes another module\'s table', 'A table belongs to the module of its entity class. Writes from elsewhere skip its cache and audit rules.'],
		'two-way': ['Modules that use each other', 'A few links go the wrong way. Remove them and the dependency is one-way again.'],
		'shallow-module': ['Shallow modules', 'Many modules use many small entry points, so users depend on details.'],
		'god-class': ['Classes that do too much', 'Large, complex classes that most changes in their area touch.'],
	};
	const openKinds = new Set(['ai-contract', 'foreign-table-write', 'two-way']);
	const openLows = new Set();
	let problemMain = null;
	let savedDetail = null;

	async function findProblems() {
		if (!server) {
			return;
		}
		const st = document.getElementById('problems-status');
		st.textContent = 'Scanning…';
		try {
			lastProblems = await api('/api/problems');
		} catch (e) {
			st.textContent = e.message;
			return;
		}
		const count = sev => lastProblems.problems.filter(p => p.severity === sev).length;
		st.textContent = `${count('high')} high, ${count('medium')} medium, ${count('low')} low. Click one to see it on the map.`;
		renderProblemList();
		// Open the problem in the address (it survives a reload or a rescan), else the first one.
		const wanted = decodeURIComponent(location.hash.replace(/^#problem=/, ''));
		const p = lastProblems.problems.find(x => x.id === wanted) ?? (location.hash === '#map' ? null : lastProblems.problems[0]);
		if (p) {
			showProblem(p);
		}
	}

	function renderProblemList() {
		const el = document.getElementById('problem-list');
		el.innerHTML = '';
		if (!lastProblems) {
			return;
		}
		for (const [kind, [label, help]] of Object.entries(KIND_LABELS)) {
			const group = lastProblems.problems.filter(p => p.kind === kind);
			if (group.length === 0) {
				continue;
			}
			const box = document.createElement('details');
			box.className = 'problem-kind';
			box.open = openKinds.has(kind);
			box.ontoggle = () => (box.open ? openKinds.add(kind) : openKinds.delete(kind));
			box.innerHTML = `<summary>${esc(label)} <span class="n">${group.length}</span></summary><div class="muted kind-help">${esc(help)}</div>`;
			// Low ones wait behind a button, so the list starts with what is worth fixing.
			const lows = group.filter(p => p.severity === 'low');
			const showAll = openLows.has(kind) || lows.length === group.length || lows.includes(problemView);
			for (const p of showAll ? group : group.filter(x => x.severity !== 'low')) {
				const row = document.createElement('button');
				row.className = `prow ${p.severity}${p === problemView ? ' on' : ''}`;
				row.title = `${p.severity}: ${p.title}`;
				row.innerHTML = `<span class="dot"></span><span class="t">${esc(p.title)}</span>`;
				row.onclick = () => (p === problemView ? leaveProblem() : showProblem(p));
				box.append(row);
			}
			if (!showAll) {
				const more = document.createElement('button');
				more.className = 'prow more';
				more.textContent = `Show ${lows.length} low`;
				more.onclick = () => {
					openLows.add(kind);
					renderProblemList();
				};
				box.append(more);
			}
			el.append(box);
		}
	}

	/// The bubbles a problem is about: its places, and when it has no bad links to draw,
	/// what its main bubble uses and what uses it.
	function problemNodes(p) {
		const hasLinks = p.places.some(x => x.fromId != null && x.toId != null);
		// With bad links to draw, a whole module in p.nodes would bury them: keep only its classes in the places.
		const own = p.nodes.filter(id => !hasLinks || byId.get(id)?.data.kind !== 'group');
		const ids = new Set([...own, ...p.places.flatMap(x => [x.fromId, x.toId]).filter(id => id != null)]);
		if (!hasLinks) {
			const main = byId.get(p.nodes[0]);
			const asModule = n => (p.kind === 'shallow-module' ? n.path[Math.min(2, n.depth)] : n);
			for (const e of edges) {
				if (e.k === 'db-read') {
					continue;
				}
				const s = byId.get(e.s);
				const t = byId.get(e.t);
				if (isInside(s, main) && !isInside(t, main)) {
					ids.add(asModule(t).data.id);
				} else if (isInside(t, main) && !isInside(s, main)) {
					ids.add(asModule(s).data.id);
				}
			}
		}
		return [...ids].map(id => byId.get(id)).filter(Boolean);
	}

	function showProblem(p) {
		if (!problemView) {
			savedDetail = detail;
		}
		problemView = p;
		problemMain = byId.get(p.nodes[0]);
		history.replaceState(null, '', `#problem=${encodeURIComponent(p.id)}`);
		const nodes = problemNodes(p);
		const keep = new Set(nodes.flatMap(n => n.path));
		problemHidden.clear();
		for (const n of keep) {
			for (const c of n.allChildren ?? []) {
				if (!keep.has(c) && !nodes.some(k => isInside(c, k))) {
					problemHidden.add(c.data.path);
				}
			}
		}
		violations = p.places.filter(x => x.fromId != null && x.toId != null).map(x => ({ fromId: x.fromId, toId: x.toId, rule: p.title }));
		kindOn.set('violation', true);
		detail = p.kind === 'shallow-module' ? 2 : 4;
		applyHidden();
		focus = root;
		selected = null;
		flagged = new Set(p.nodes.filter(id => byId.get(id)?.visible));
		lastLink = null;
		chosenLink = null;
		resultsTab = 'problem';
		syncControls();
		renderProblemList();
		renderBanner();
		renderResults();
		zoom(root);
	}

	function leaveProblem() {
		history.replaceState(null, '', '#map');
		problemView = null;
		problemMain = null;
		violations = [...contractBreaks];
		detail = savedDetail ?? detail;
		flagged = new Set();
		lastLink = null;
		chosenLink = null;
		applyHidden();
		focus = root;
		syncControls();
		renderProblemList();
		renderBanner();
		renderResults();
		zoom(root);
	}

	function renderBanner() {
		const el = document.getElementById('problem-banner');
		el.hidden = !problemView;
		if (!problemView) {
			return;
		}
		el.innerHTML = '<span>Only the parts in this problem are shown. Click a red line to see where.</span> <button>Back to full map</button>';
		el.querySelector('button').onclick = leaveProblem;
	}

	/// Places grouped by the class that does it: one row per class and note, with each file:line and its code.
	function placesHtml(places) {
		const groups = d3.groups(places, x => (x.who ? `${x.who}|${x.note}` : x.text));
		return '<ul class="places">' + groups.map(([, xs]) => {
			const x = xs[0];
			const slash = (x.who ?? '').lastIndexOf('/');
			const label = x.who
				? `<b>${esc(x.who.slice(slash + 1))}</b> <span class="muted">${esc(x.who.slice(0, slash))}</span> · ${esc(x.note)}`
				: esc(x.text.replace(/ at [^ ]+:\d+$/, ''));
			const ats = xs.filter(y => y.at).map(y => `<div class="use"><span class="at">${esc(y.at.file)}:${y.at.line}</span>${y.at.code ? ` <code>${esc(y.at.code.trim().slice(0, 160))}</code>` : ''}</div>`).join('');
			return `<li>${label}${ats}</li>`;
		}).join('') + '</ul>';
	}

	function renderProblem(el) {
		const p = problemView;
		el.insertAdjacentHTML('beforeend', `<div class="problem ${p.severity}">
			<div class="problem-title"><span class="sev ${p.severity}">${p.severity}</span> ${esc(p.title)}</div>
			<div class="problem-text"><b>Why it matters.</b> ${esc(p.why)}</div>
			<div class="problem-text"><b>Fix.</b> ${esc(p.fix)}</div>
			<div class="problem-text"><b>Where</b> (${p.places.length})</div>
			${placesHtml(p.places)}
			<div class="actions"><button class="back">Back to full map</button></div>
		</div>`);
		el.querySelector('.back').onclick = leaveProblem;
	}

	/// The solution this map shows, and a way to point the tool at another solution, checkout or worktree.
	async function initRepo() {
		if (!server) {
			return;
		}
		const { repo } = await api('/api/repo');
		document.getElementById('repo-row').hidden = false;
		document.getElementById('repo-path').textContent = repo;
		document.getElementById('repo-change').onclick = async () => {
			const path = prompt('Folder that holds the .sln or .slnx, or the solution file itself (ArchMap remembers it):', repo);
			if (!path || path === repo) {
				return;
			}
			document.getElementById('repo-path').textContent = 'Scanning (about 30 s)…';
			try {
				await api('/api/repo', {
					method: 'POST',
					headers: { 'content-type': 'application/json' },
					body: JSON.stringify({ path }),
				});
				location.reload();
			} catch (e) {
				document.getElementById('repo-path').textContent = repo;
				alert(e.message);
			}
		};
	}

	function initAnalyze() {
		const rescan = document.getElementById('rescan');
		rescan.onclick = async () => {
			rescan.disabled = true;
			rescan.textContent = 'Scanning…';
			try {
				await api('/api/rescan', { method: 'POST' });
				location.reload();
			} catch (e) {
				rescan.disabled = false;
				rescan.textContent = 'Rescan';
				alert(e.message);
			}
		};
		if (server) {
			findProblems();
		} else {
			rescan.hidden = true;
			document.getElementById('problems-status').textContent = 'Start the tool with `pnpm serve` to find problems; this page only shows the map.';
		}
		renderScope();
		if (!server) {
			document.getElementById('analyze').classList.add('offline');
			status('Start the tool with `pnpm serve` to run analyses; this page only shows the map.');
			for (const id of ['run', 'ask-ai', 'rules-save', 'rules-new', 'scope-picked', 'rules', 'rules-file']) {
				document.getElementById(id).disabled = true;
			}
			return;
		}
		loadRulesList();
		document.getElementById('rules-file').onchange = e => loadRules(e.target.value);
		document.getElementById('rules-new').onclick = () => {
			document.getElementById('rules-file').value = '';
			document.getElementById('rules').value = RULES_TEMPLATE.replace('Shop.Domain/Orders', scope[0] ?? selected?.data.path ?? root.children?.[0]?.data.path ?? 'Shop.Domain/Orders');
		};
		document.getElementById('rules-save').onclick = async () => {
			const current = document.getElementById('rules-file').value;
			const name = prompt('Save rules as (letters, digits, dashes):', current || (scope[0] ?? 'rules').split('/').pop().toLowerCase().replace(/[^a-z0-9-]+/g, '-'));
			if (!name) {
				return;
			}
			try {
				await api(`/api/rules/${name}`, { method: 'PUT', body: document.getElementById('rules').value });
				await loadRulesList(name);
				status(`Saved rules/${name}.yaml.`);
			} catch (e) {
				status(e.message, true);
			}
		};
		document.getElementById('scope-picked').onclick = () => {
			const paths = picked.size ? [...picked].map(n => n.data.path) : selected ? [selected.data.path] : [];
			if (paths.length) {
				setScope(paths);
			}
		};
		document.getElementById('run').onclick = runAnalysis;
		document.getElementById('ask-ai').onclick = askAi;
		document.getElementById('results-close').onclick = () => {
			document.getElementById('results').hidden = true;
			requestAnimationFrame(resize);
			lastLink = null;
			chosenLink = null;
			gEdges.selectAll('path.edge').classed('chosen', false);
		};
	}

	function fmt(n) {
		return d3.format(',')(Math.round(n));
	}

	function esc(s) {
		return String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
	}

	// ---- panel sections ------------------------------------------------------
	// The gear in the panel's header turns sections on and off. The choice is kept in
	// localStorage, so a reload shows only the sections you want.
	const SECTIONS = [
		{ id: 'map-settings', label: 'Map settings' },
		{ id: 'problems-panel', label: 'Problems' },
		{ id: 'find-panel', label: 'Find and hide' },
		{ id: 'rules-panel', label: 'Check a part against rules' },
		{ id: 'details-panel', label: 'Selected bubble' },
	];
	const SECTIONS_KEY = 'arch-map.sections-off';
	const FOLDED_KEY = 'arch-map.sections-folded';

	// Each section's title has a chevron: clicking the title folds the section down to it.
	// Folded sections are kept in localStorage too.
	function initFolding() {
		const folded = new Set(JSON.parse(localStorage.getItem(FOLDED_KEY) ?? '[]'));
		for (const s of SECTIONS) {
			const section = document.getElementById(s.id);
			const head = section.querySelector('.section-head');
			const title = head.querySelector('h2');
			const chevron = document.createElement('span');
			chevron.className = 'chevron';
			chevron.textContent = '▾';
			title.prepend(chevron);
			title.tabIndex = 0;
			title.setAttribute('role', 'button');
			const fold = on => {
				section.classList.toggle('folded', on);
				title.setAttribute('aria-expanded', String(!on));
				title.title = on ? 'Show this section' : 'Fold this section';
			};
			fold(folded.has(s.id));
			const toggle = () => {
				if (folded.has(s.id)) {
					folded.delete(s.id);
				} else {
					folded.add(s.id);
				}
				localStorage.setItem(FOLDED_KEY, JSON.stringify([...folded]));
				fold(folded.has(s.id));
			};
			title.onclick = toggle;
			title.onkeydown = e => {
				if (e.key === 'Enter' || e.key === ' ') {
					e.preventDefault();
					toggle();
				}
			};
		}
	}

	function initSections() {
		initFolding();
		const off = new Set(JSON.parse(localStorage.getItem(SECTIONS_KEY) ?? '[]').map(id => (id === 'details' ? 'details-panel' : id)));
		const btn = document.getElementById('sections-btn');
		const menu = document.getElementById('sections-menu');
		const apply = () => {
			for (const s of SECTIONS) {
				document.getElementById(s.id).classList.toggle('section-off', off.has(s.id));
			}
		};
		menu.innerHTML = '<div class="sections-title">Show in this panel</div>' + SECTIONS.map(s =>
			`<label><input type="checkbox" data-id="${s.id}" ${off.has(s.id) ? '' : 'checked'}> ${esc(s.label)}</label>`).join('');
		const set = (id, on) => {
			if (on) {
				off.delete(id);
			} else {
				off.add(id);
			}
			localStorage.setItem(SECTIONS_KEY, JSON.stringify([...off]));
			menu.querySelector(`input[data-id="${id}"]`).checked = on;
			apply();
		};
		menu.onchange = e => set(e.target.dataset.id, e.target.checked);
		// Each section's × is another way to uncheck its box.
		for (const x of document.querySelectorAll('[data-close]')) {
			x.onclick = () => set(x.dataset.close, false);
		}
		const show = open => {
			menu.hidden = !open;
			btn.setAttribute('aria-expanded', String(open));
		};
		btn.onclick = e => {
			e.stopPropagation();
			show(menu.hidden);
		};
		document.addEventListener('click', e => {
			if (!menu.hidden && !menu.contains(e.target)) {
				show(false);
			}
		});
		document.addEventListener('keydown', e => {
			if (e.key === 'Escape' && !menu.hidden) {
				e.stopPropagation();
				show(false);
			}
		});
		apply();
	}

	document.getElementById('meta').textContent = `${fmt(data.nodes.length)} nodes · ${fmt(edges.length)} links · commit ${data.commit} · ${data.generatedUtc}`;
	minLinks = saved.minLinks ?? 3;
	document.getElementById('color-by').value = colorBy;
	renderKinds();
	syncControls();
	renderDetails();
	renderHidden();
	initAnalyze();
	initRepo();
	initSections();
	resize();
	render();
})();
