#!/usr/bin/env node
// Answers questions about the last arch-map scan (<data folder>/out/graph.json and arch-report.json)
// without rescanning. Run `node tools/arch-map/query.mjs help` for the commands.
import { readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { homedir } from 'node:os';

// The same data folder as the C# tool: ARCH_MAP_DATA, then $XDG_DATA_HOME/arch-map, then ~/.local/share/arch-map.
const dataDir = process.env.ARCH_MAP_DATA?.replace('~', homedir()) ?? join(process.env.XDG_DATA_HOME || join(homedir(), '.local', 'share'), 'arch-map');
const outDir = join(dataDir, 'out');
const COUPLING = ['ref', 'message', 'actor'];
const ALL_KINDS = ['ref', 'message', 'actor', 'db-write', 'db-read'];

const HELP = `arch-map query: questions about the last scan (run \`pnpm map\` in tools/arch-map first).

  find <text>                 nodes whose name or path contains the text
  show <node>                 what a node is, its size, and its module's coupling numbers
  uses <node>                 what it depends on, grouped by the nearest useful level
  used-by <node>              what depends on it
  why <from> <to>             every link from inside <from> to inside <to>, with file:line evidence
  impact <node>               modules that depend on it directly or through others, by distance
  candidates [--category c] [--min-score n] [--limit n]
                              candidate gaps from arch-report.json
  candidate <id>              one candidate in full

  <node> is a path (Shop.Domain/Orders, Shop.Api/(root)/OrdersController) or a unique name (OrderService).
  --kinds ref,message,...     link kinds to follow (default: ref,message,actor for coupling;
                              all kinds for uses/used-by/why). Kinds: ${ALL_KINDS.join(', ')}
  --json                      machine-readable output`;

function parseArgs(argv) {
	const opts = { _: [] };
	for (let i = 0; i < argv.length; i++) {
		const a = argv[i];
		if (a.startsWith('--')) {
			const key = a.slice(2);
			const next = argv[i + 1];
			if (next !== undefined && !next.startsWith('--') && ['kinds', 'category', 'min-score', 'limit'].includes(key)) {
				opts[key] = next;
				i++;
			} else {
				opts[key] = true;
			}
		} else {
			opts._.push(a);
		}
	}
	return opts;
}

function load(name) {
	const file = join(outDir, name);
	if (!existsSync(file)) {
		fail(`${file} is missing: run \`pnpm map\` in tools/arch-map first.`);
	}
	return JSON.parse(readFileSync(file, 'utf8'));
}

function fail(message, code = 1) {
	console.error(message);
	process.exit(code);
}

const opts = parseArgs(process.argv.slice(2));
const [command, ...args] = opts._;
if (!command || command === 'help' || opts.help) {
	console.log(HELP);
	process.exit(0);
}

const graph = load('graph.json');
const report = existsSync(join(outDir, 'arch-report.json')) ? load('arch-report.json') : { modules: [], candidates: [] };
const nodes = graph.nodes;
const children = new Map();
for (const n of nodes) {
	n.depth = n.path ? n.path.split('/').length : 0;
	if (n.parent >= 0) {
		if (!children.has(n.parent)) {
			children.set(n.parent, []);
		}
		children.get(n.parent).push(n);
	}
}
const byPath = new Map(nodes.map(n => [n.path, n]));

function ancestors(n) {
	const list = [];
	for (let c = n; c; c = c.parent >= 0 ? nodes[c.parent] : null) {
		list.unshift(c);
	}
	return list;
}
const pathCache = new Map();
function chain(n) {
	let c = pathCache.get(n.id);
	if (!c) {
		c = ancestors(n);
		pathCache.set(n.id, c);
	}
	return c;
}
const isInside = (n, a) => chain(n)[a.depth] === a;
const moduleOf = n => chain(n)[Math.min(2, n.depth)];

function resolve(arg) {
	if (!arg) {
		fail('A node is needed. Try `find <text>` first.');
	}
	if (byPath.has(arg)) {
		return byPath.get(arg);
	}
	const lower = arg.toLowerCase();
	const tries = [
		n => n.path.toLowerCase().endsWith('/' + lower),
		n => n.name.toLowerCase() === lower,
		n => n.path.toLowerCase().includes(lower),
	];
	for (const t of tries) {
		const hits = nodes.filter(t);
		if (hits.length === 1) {
			return hits[0];
		}
		if (hits.length > 1) {
			fail(`"${arg}" matches ${hits.length} nodes; use a path:\n` + hits.slice(0, 20).map(h => `  ${h.path}`).join('\n'), 2);
		}
	}
	fail(`Nothing matches "${arg}".`, 2);
}

function kinds(defaults) {
	const list = typeof opts.kinds === 'string' ? opts.kinds.split(',') : defaults;
	return new Set(list);
}

function out(data, text) {
	console.log(opts.json ? JSON.stringify(data, null, 2) : text());
}

function lines(n) {
	if (n.kind !== 'group') {
		return n.loc;
	}
	return (children.get(n.id) ?? []).reduce((s, c) => s + lines(c), 0);
}

/// The other side of a link, at the level nearest to `n`: siblings close by, modules further away.
function near(n, other) {
	const a = chain(n);
	const b = chain(other);
	let lca = 0;
	while (lca < n.depth && b[lca + 1] === a[lca + 1]) {
		lca++;
	}
	return b[Math.min(other.depth, Math.max(lca + 1, 2))];
}

function connections(n, outgoing, allowed) {
	const rows = new Map();
	for (const e of graph.edges) {
		if (!allowed.has(e.k)) {
			continue;
		}
		const s = nodes[e.s];
		const t = nodes[e.t];
		const sIn = isInside(s, n);
		const tIn = isInside(t, n);
		if (sIn === tIn || sIn !== outgoing) {
			continue;
		}
		const other = near(n, outgoing ? t : s);
		const row = rows.get(other.id) ?? { path: other.path, links: 0, kinds: {} };
		row.links++;
		row.kinds[e.k] = (row.kinds[e.k] ?? 0) + 1;
		rows.set(other.id, row);
	}
	return [...rows.values()].sort((a, b) => b.links - a.links);
}

function formatKinds(k) {
	return Object.entries(k).map(([kind, count]) => `${kind} ${count}`).join(', ');
}

switch (command) {
	case 'find': {
		const term = (args[0] ?? '').toLowerCase();
		const hits = nodes.filter(n => n.path.toLowerCase().includes(term)).slice(0, 40);
		out(hits.map(h => ({ path: h.path, kind: h.kind })), () => hits.map(h => `${h.path}  (${h.kind})`).join('\n') || 'No match.');
		break;
	}
	case 'show': {
		const n = resolve(args[0]);
		const m = report.modules.find(x => x.module === moduleOf(n).path);
		const data = { path: n.path, kind: n.kind, file: n.file, namespace: n.detail, lines: lines(n), commitsLastYear: n.churn, testTypes: n.tests, module: m };
		out(data, () => [
			`${n.path}  (${n.kind})`,
			n.file ? `file: ${n.file}` : null,
			`lines: ${lines(n)}`,
			n.kind !== 'group' ? `commits last year: ${n.churn} · test types naming it: ${n.tests}` : null,
			m ? `module ${m.module}: used by ${m.usedBy} modules, uses ${m.uses}, instability ${m.instability}, abstract ${m.abstractness}, distance ${m.distance}${m.cycleSize ? `, in a ${m.cycleSize}-module cycle` : ''}` : null,
		].filter(Boolean).join('\n'));
		break;
	}
	case 'uses':
	case 'used-by': {
		const n = resolve(args[0]);
		const rows = connections(n, command === 'uses', kinds(ALL_KINDS));
		out(rows, () => `${n.path} ${command === 'uses' ? 'uses' : 'is used by'} ${rows.length}:\n` + rows.map(r => `  ${r.path}  ${r.links} (${formatKinds(r.kinds)})`).join('\n'));
		break;
	}
	case 'why': {
		const from = resolve(args[0]);
		const to = resolve(args[1]);
		const allowed = kinds(ALL_KINDS);
		const hits = graph.edges.filter(e => allowed.has(e.k) && isInside(nodes[e.s], from) && isInside(nodes[e.t], to));
		const data = hits.map(e => ({ from: nodes[e.s].path, to: nodes[e.t].path, kind: e.k, count: e.n, via: e.via, at: e.at }));
		out(data, () => {
			if (hits.length === 0) {
				return `No ${[...allowed].join('/')} links from ${from.path} to ${to.path}.`;
			}
			const textRows = data.map(d => [
				`${d.from} → ${d.to}  [${d.kind}${d.count > 1 ? ` ×${d.count}` : ''}]${d.via ? `  via ${d.via.join(', ')}` : ''}`,
				...(d.at ?? []).map(a => `    ${a.file}:${a.line}  ${a.code}`),
			].join('\n'));
			return `${hits.length} link(s) from ${from.path} to ${to.path}:\n` + textRows.join('\n');
		});
		break;
	}
	case 'impact': {
		const n = resolve(args[0]);
		const allowed = kinds([...COUPLING]);
		const reverse = new Map();
		for (const e of graph.edges) {
			if (!allowed.has(e.k)) {
				continue;
			}
			const s = moduleOf(nodes[e.s]);
			const t = isInside(nodes[e.t], n) ? n : moduleOf(nodes[e.t]);
			if (s === t || isInside(s, n)) {
				continue;
			}
			if (!reverse.has(t.id)) {
				reverse.set(t.id, new Set());
			}
			reverse.get(t.id).add(s);
		}
		const distance = new Map([[n.id, 0]]);
		const queue = [n];
		while (queue.length) {
			const c = queue.shift();
			for (const s of reverse.get(c.id) ?? []) {
				if (!distance.has(s.id)) {
					distance.set(s.id, distance.get(c.id) + 1);
					queue.push(s);
				}
			}
		}
		const rows = [...distance.entries()].filter(([id]) => id !== n.id).map(([id, d]) => ({ path: nodes[id].path, distance: d })).sort((a, b) => a.distance - b.distance || a.path.localeCompare(b.path));
		out(rows, () => {
			const groups = Object.groupBy(rows, r => r.distance);
			return `${rows.length} modules depend on ${n.path} (${[...allowed].join(', ')}):\n`
				+ Object.entries(groups).map(([d, list]) => `  ${d === '1' ? 'directly' : `${d} steps away`} (${list.length}): ${list.map(r => r.path).join(', ')}`).join('\n');
		});
		break;
	}
	case 'candidates': {
		let list = report.candidates;
		if (typeof opts.category === 'string') {
			list = list.filter(c => c.category === opts.category);
		}
		if (typeof opts['min-score'] === 'string') {
			list = list.filter(c => c.score >= Number(opts['min-score']));
		}
		const limit = typeof opts.limit === 'string' ? Number(opts.limit) : 30;
		const shown = list.slice(0, limit);
		out(shown, () => `${list.length} candidate(s)${list.length > shown.length ? `, first ${shown.length}` : ''}:\n`
			+ shown.map(c => `  ${String(c.score).padStart(3)}  ${c.id}\n       ${c.title}`).join('\n'));
		break;
	}
	case 'candidate': {
		const c = report.candidates.find(x => x.id === args[0]) ?? fail(`No candidate with id ${args[0]}.`, 2);
		out(c, () => [
			`${c.title}`,
			`${c.id} · ${c.category} · score ${c.score}`,
			'',
			c.why,
			'',
			'Evidence:',
			...c.evidence.map(e => `  - ${e}`),
			'',
			'Typical fixes:',
			...c.fixShapes.map(f => `  - ${f}`),
			'',
			'Check:',
			...c.verify.map(v => `  - ${v}`),
		].join('\n'));
		break;
	}
	default:
		fail(`Unknown command "${command}".\n\n${HELP}`);
}
