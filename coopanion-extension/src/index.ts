import type { WorldDefinition } from 'cortico/world.ts';
import type { ToolDef } from 'cortico/core/types.ts';
import { fileURLToPath } from 'node:url';

const ENV_PROMPT_FILE = fileURLToPath(new URL('./ENV_PROMPT.md', import.meta.url));

/** ShopBridge 模组监听的地址。游戏没开或模组没装时所有工具都会明确失败。 */
const BASE = 'http://127.0.0.1:17890';
const TIMEOUT_MS = 15000;

type Json = Record<string, unknown>;

async function get(path: string): Promise<Json> {
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), TIMEOUT_MS);
  try {
    const res = await fetch(BASE + path, { signal: ctrl.signal });
    const text = await res.text();
    if (!text) return { ok: false, error: '空响应' };
    try {
      return JSON.parse(text) as Json;
    } catch {
      return { ok: false, error: '响应不是 JSON：' + text.slice(0, 200) };
    }
  } finally {
    clearTimeout(timer);
  }
}

async function act(path: string): Promise<Json> {
  return get(path);
}

/** 排进动作队列的接口立刻返回 queued，真正的副作用稍后才发生。 */
async function queue(path: string, waitMs = 2500): Promise<Json> {
  const r = await get(path);
  if (waitMs > 0) await sleep(waitMs);
  return r;
}

const sleep = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms));
const enc = (v: unknown): string => encodeURIComponent(String(v ?? ''));

function fail(error: unknown): { text: string; failed: true } {
  const msg = error instanceof Error ? error.message : String(error);
  return { text: '调用失败：' + msg, failed: true };
}

function isOffline(r: Json): boolean {
  return r.ok !== true || r.error !== undefined;
}

/** 灯牌与证书是展示品，永远不该被当成货物挪上柜台。 */
function isDisplayOnly(id: string): boolean {
  return id.startsWith('sign_') || id.startsWith('cert');
}

type Note = { name?: string; effect?: string };
type Feature = { id?: string; public?: string; actual?: string; mod?: number };
type TagItem = { i?: number; id: string; name: string; tags?: string[]; types?: string[]; contraband?: boolean; stolen?: boolean; heat?: number; value?: number; price?: number; inspectable?: boolean; issues?: string[]; events?: Note[]; features?: Feature[] };

/** 这些类型是文件、工具、容器、机器、彩票，不能当货卖。 */
const NON_GOODS_TYPES = ['NOT_FOR_RESALE', 'DOCUMENT', 'STORAGE', 'MACHINE', 'LOTTERY'];
const TAG_ALIASES: Record<string, string[]> = {
  HOUSEHOLD: ['HOUSEHOLD_GOOD'], HOUSEHOLD_GOOD: ['HOUSEHOLD'],
  BREVAGE: ['BEVERAGE'], BEVERAGE: ['BREVAGE'],
  MEDICAL_SUPPLY: ['MEDICAL'], MEDICAL: ['MEDICAL_SUPPLY'],
  WATER: ['WATER_RATION'], WATER_RATION: ['WATER'],
};

function allTypesOf(it: { tags?: string[]; types?: string[] }): string[] {
  const set = new Set<string>();
  for (const t of it.types ?? []) set.add(String(t).toUpperCase());
  for (const t of it.tags ?? []) set.add(String(t).toUpperCase());
  return [...set];
}

/** 能不能当货卖：文件、笔记、工具、容器、机器、灯牌、证书都不行。 */
function isGoods(it: { id?: string; tags?: string[]; types?: string[] }): boolean {
  const id = String(it.id ?? '');
  if (isDisplayOnly(id)) return false;
  const types = allTypesOf(it);
  if (NON_GOODS_TYPES.some(t => types.includes(t))) return false;
  if (/^(tutorial|guide)/i.test(id) || /_guide$/i.test(id)) return false;
  return true;
}

function itemFlags(it: TagItem): string {
  let out = '';
  if (it.contraband === true) out += ' [违禁]';
  if (it.stolen === true) out += ' [赃物' + (typeof it.heat === 'number' && it.heat > 0 ? ' 热度' + it.heat : '') + ']';
  if (it.inspectable === true) out += ' [可检查·可能假货]';
  if (it.issues && it.issues.length) out += ' [有问题:' + it.issues.join(',') + ']';
  return out;
}

function priceNotes(it: { events?: Note[]; features?: Feature[] }): string {
  const out: string[] = [];
  for (const ev of it.events ?? []) {
    if (!ev) continue;
    out.push('事件「' + String(ev.name ?? '') + '」' + String(ev.effect ?? ''));
  }
  for (const f of it.features ?? []) {
    if (!f) continue;
    const txt = String(f.actual ?? '') || String(f.public ?? '') || String(f.id ?? '');
    if (!txt) continue;
    out.push(txt + (typeof f.mod === 'number' && f.mod !== 0 ? '(' + f.mod + ')' : ''));
  }
  return out.length ? ' [' + out.join('；') + ']' : '';
}

async function magnifierPresent(): Promise<boolean> {
  const r = await get('/tags');
  const inv = ((r.regions ?? {}) as Record<string, TagItem[]>).inv ?? [];
  return inv.some(x => x.id === 'magnifier');
}

/** 可检查物品的验货门槛：没有放大镜或验出问题就返回原因，否则 null。 */
async function inspectableProblem(items: TagItem[]): Promise<string | null> {
  const insp = items.filter(x => x.inspectable === true);
  if (!insp.length) return null;
  if (!(await magnifierPresent())) return '这批货里有可检查物品（可能假货），但主库存没有放大镜，不买';
  const bad = insp.filter(x => (x.issues ?? []).length > 0);
  if (bad.length) {
    return '验出问题：' + bad.map(x => x.id + '(' + (x.issues ?? []).join(',') + ')').join('；') + '，是假货，不买';
  }
  return null;
}

function matchesTags(it: { tags?: string[]; types?: string[] }, want: string[]): boolean {
  const types = allTypesOf(it);
  for (const w of want) {
    if (types.includes(w)) return true;
    for (const a of TAG_ALIASES[w] ?? []) if (types.includes(a)) return true;
  }
  return false;
}

type RegionTable = Record<string, { items?: { id: string; name: string }[] } | null>;

async function regionTable(): Promise<RegionTable> {
  const r = await get('/regions');
  return (r.regions ?? {}) as RegionTable;
}

/** 客人带来的货通常落在 front，挪到柜台才进得了交易界面。 */
async function customerGoodsToCounter(): Promise<number> {
  let moved = 0;
  for (let guard = 0; guard < 40; guard++) {
    const table = await regionTable();
    const list = table.front?.items ?? [];
    if (!list.length) break;
    await act('/regmove?from=front&i=0&to=back');
    moved++;
    await sleep(600);
  }
  return moved;
}

/** 只在指定前缀的按钮里找完全相同的文字，避免「5」误点到别的按钮。 */
async function clickExact(text: string, goPrefix?: string): Promise<boolean> {
  const list = await buttons();
  const hit = list.find(b => (b.text ?? '').trim() === text && (!goPrefix || (b.go ?? '').startsWith(goPrefix)));
  if (!hit) return false;
  await act('/uiclick?i=' + hit.index);
  return true;
}

/** 读屏：把当前界面上的文字取回来，用于看对话、看菜单。 */
async function screenTexts(): Promise<string[]> {
  const r = await get('/texts');
  const list = (r.texts as { text?: string }[] | undefined) ?? [];
  return list.map(x => String(x.text ?? '').replace(/<[^>]*>/g, '').trim()).filter(t => t.length > 0 && !/^\d+$/.test(t));
}

type UiButton = { index: number; go?: string; text?: string; active?: boolean; interactable?: boolean };

async function buttons(): Promise<UiButton[]> {
  const ui = await get('/ui');
  return ((ui.buttons as UiButton[] | undefined) ?? []);
}

/** 只找不点：返回符合文字的可用按钮，供「先判断再点」的流程使用。 */
async function findClickable(...needles: string[]): Promise<UiButton[]> {
  const list = await buttons();
  const out: UiButton[] = [];
  for (const needle of needles) {
    for (const b of list) {
      if (b.active === false || b.interactable === false) continue;
      if (!(b.text ?? '').includes(needle)) continue;
      if (!out.includes(b)) out.push(b);
    }
  }
  return out;
}

/** 按界面文字找按钮并点击，返回点到的文字，找不到返回 null。 */
async function clickByText(...needles: string[]): Promise<string | null> {
  const list = await buttons();
  for (const needle of needles) {
    const hit = list.find(b => (b.text ?? '').includes(needle) && b.active !== false && b.interactable !== false);
    if (hit) {
      await act('/uiclick?i=' + hit.index);
      return hit.text ?? needle;
    }
  }
  return null;
}

/** 单件收购按钮：「购买」但绝不是「批发」。 */
async function clickBuyOneButton(): Promise<string | null> {
  const list = await buttons();
  const hit = list.find(b => (b.text ?? '').includes('购买') && !(b.text ?? '').includes('批发')
    && b.active !== false && b.interactable !== false);
  if (!hit) return null;
  await act('/uiclick?i=' + hit.index);
  return hit.text ?? '购买';
}

/** 买完之后把柜台上的货收进主库存，别堆在谈判台上。 */
async function counterToStorage(): Promise<number> {
  let moved = 0;
  for (let guard = 0; guard < 40; guard++) {
    const table = await regionTable();
    const list = table.back?.items ?? [];
    if (!list.length) break;
    await act('/regmove?from=back&i=0&to=inv');
    moved++;
    await sleep(600);
  }
  return moved;
}

/** 按客人的 buyTags 只把对得上的货摆上柜台；柜台上不对的退回橱窗。文件/工具不动。 */
type BuyableItem = { region: string; i: number; id: string; name: string; buying: boolean; refusing?: boolean; value?: number; price?: number; contraband?: boolean; stolen?: boolean; heat?: number; events?: Note[]; features?: Feature[] };

async function stockMatching(want: string[], opts?: { budget?: number; requireVariety?: boolean; excludeContraband?: boolean }): Promise<number> {
  // 用游戏自己的 IsClientBuyingThisItem 判断（能认 buyIds、ALL_TYPE、ALL_TYPE_EXCEPT_CONTRABAND 等规则）。
  for (let guard = 0; guard < 40; guard++) {
    const b = await get('/buyable');
    const items = (b.items as BuyableItem[] | undefined) ?? [];
    if (!items.length) break;
    const bad = items.find(x => x.region === 'back' && !x.buying);
    if (!bad) break;
    const dest = (bad.stolen === true && Number(bad.heat ?? 0) > 0) ? 'inv' : 'showcase';
    await act('/regmove?from=back&i=' + bad.i + '&to=' + dest);
    await sleep(500);
  }
  let put = 0;
  const seen = new Set<string>();
  let full = false;
  for (let guard = 0; guard < 40 && !full; guard++) {
    const b = await get('/buyable');
    const items = (b.items as BuyableItem[] | undefined) ?? [];
    const cand = items.find(x => (x.region === 'showcase' || x.region === 'inv') && x.buying
      && !(opts?.requireVariety && seen.has(x.id)) && !(opts?.excludeContraband && x.contraband === true));
    if (!cand) break;
    const region = cand.region;
    await act('/regmove?from=' + region + '&i=' + cand.i + '&to=back');
    await sleep(600);
    if (opts?.budget && opts.budget > 0) {
      const st = await get('/state');
      const sellable = (st.sellable as { offer?: number }[] | undefined) ?? [];
      const totalOffer = sellable.reduce((sum, x) => sum + Number(x.offer ?? 0), 0);
      if (totalOffer > opts.budget) {
        const backList = (((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>).back ?? [];
        const bi = backList.findIndex(x => x.id === cand.id);
        if (bi >= 0) await act('/regmove?from=back&i=' + bi + '&to=' + region);
        await sleep(400);
        full = true;
        break;
      }
    }
    seen.add(cand.id);
    put++;
  }
  return put;
}

/** 把橱窗里的真实货物全部挪到谈判柜台，返回挪了几件。灯牌证书不动。 */
async function goodsToCounter(skipContraband = false): Promise<number> {
  let moved = 0;
  for (let guard = 0; guard < 40; guard++) {
    const r = await get('/tags');
    const list = ((r.regions ?? {}) as Record<string, TagItem[]>).showcase ?? [];
    const idx = list.findIndex(x => isGoods(x) && !(skipContraband && x.contraband === true));
    if (idx < 0) break;
    await act('/regmove?from=showcase&i=' + idx + '&to=back');
    moved++;
    await sleep(700);
  }
  return moved;
}

/** 把柜台上没卖掉的货收回橱窗，返回收了几件。 */
async function goodsBackToShowcase(): Promise<number> {
  let moved = 0;
  for (let guard = 0; guard < 40; guard++) {
    const r = await get('/tags');
    const list = ((r.regions ?? {}) as Record<string, TagItem[]>).back ?? [];
    const idx = list.findIndex(x => isGoods(x));
    if (idx < 0) break;
    const it = list[idx];
    const dest = (it.stolen === true && Number(it.heat ?? 0) > 0) ? 'inv' : 'showcase';
    await act('/regmove?from=back&i=' + idx + '&to=' + dest);
    moved++;
    await sleep(700);
  }
  return moved;
}

async function rawTexts(): Promise<string[]> {
  const r = await get('/texts');
  const list = (r.texts as { text?: string }[] | undefined) ?? [];
  return list.map(x => String(x.text ?? '').replace(/<[^>]*>/g, '').trim()).filter(t => t.length > 0);
}

/** 从界面上读「总计/批发价」的总价；读不到返回 null。 */
async function wholesalePrice(): Promise<number | null> {
  const rows = await rawTexts();
  for (let i = 0; i < rows.length; i++) {
    if (!/总计|批发价|总价/.test(rows[i])) continue;
    for (let j = Math.max(0, i - 3); j <= Math.min(rows.length - 1, i + 1); j++) {
      const m = rows[j].match(/(\d+)\s*\/\s*(\d+)/);
      if (m) return Number(m[2]);
    }
  }
  for (const r of rows) {
    const m = r.match(/(\d+)\s*\/\s*(\d+)/);
    if (m) return Number(m[2]);
  }
  return null;
}

async function cashNow(): Promise<number> {
  const st = await get('/state');
  return Number((st.store as { cash?: number } | undefined)?.cash ?? 0);
}

function isSecurityClient(c: Json): boolean {
  if (c.isSecurity === true) return true;
  const s = String(c.id ?? '') + ' ' + String(c.name ?? '') + ' ' + String(c.faction ?? '');
  return /security|^sec_|police|治安|警察|征用/i.test(s);
}

function clientIsSecurity(c: Json): boolean {
  return c.isSecurity === true || isSecurityClient(c);
}

async function inventoryIds(): Promise<string[]> {
  const r = await get('/tags');
  const list = ((r.regions as Record<string, { id: string }[]> | undefined)?.inv) ?? [];
  return list.map(x => x.id);
}

/** 对比收货前后的主库存，把新收的货连违禁/赃物标记一起报出来。 */
async function boughtReport(before: string[]): Promise<string> {
  const r = await get('/tags');
  const table = (r.regions ?? {}) as Record<string, { id: string; name: string; contraband?: boolean; stolen?: boolean }[]>;
  const counts: Record<string, number> = {};
  for (const id of before) counts[id] = (counts[id] ?? 0) + 1;
  const added: { id: string; name: string; contraband?: boolean; stolen?: boolean }[] = [];
  for (const it of table.inv ?? []) {
    if ((counts[it.id] ?? 0) > 0) { counts[it.id]--; continue; }
    added.push(it);
  }
  if (!added.length) return '没有新货入库。';
  return '新收的货：' + added.map(x => x.id + ' ' + x.name + (x.contraband ? ' [违禁]' : '') + (x.stolen ? ' [赃物]' : '')).join('；');
}

/** 对话选项按钮（电话里对方问问题时出现）。 */
async function choiceRows(): Promise<{ index: number; text: string; go: string }[]> {
  const btns = await buttons();
  return btns
    .filter(b => b.active !== false && /Choice/i.test(b.go ?? ''))
    .map(b => ({ index: b.index, text: (b.text ?? '').trim(), go: b.go ?? '' }));
}

async function barterText(): Promise<string> {
  const b = await get('/barter');
  if (b.present !== true) return '现在没有以物易物报价。';
  const conditions = (b.conditions as { id: string; tag: string; display?: string; offered?: string; satisfied?: boolean }[] | undefined) ?? [];
  const r = await get('/tags');
  const table = (r.regions ?? {}) as Record<string, TagItem[]>;
  const lines: string[] = [];
  for (const c of conditions) {
    const cands: string[] = [];
    for (const region of ['inv', 'showcase', 'back', 'front']) {
      for (const it of table[region] ?? []) {
        const idOk = !!c.id && it.id === c.id;
        const tagOk = !!c.tag && allTypesOf(it).includes(c.tag.toUpperCase());
        if (idOk || tagOk) cands.push(region + '#' + it.i + ' ' + it.id + ' ' + it.name);
      }
    }
    lines.push((c.satisfied ? '[已有] ' : '[缺] ') + (c.display || '') + '（要 id=' + (c.id || '-') + ' tag=' + (c.tag || '-') + '）'
      + (cands.length ? ' 候选：' + cands.join('；') : ' 库存里没有候选'));
  }
  const sets = Number(b.setCount ?? 1);
  const idx = Number(b.setIndex ?? 0) + 1;
  return '以物易物：' + (b.acceptable === true ? '条件满足，可以 ps_accept' : '还没满足条件')
    + '（第 ' + idx + '/' + sets + ' 套' + (sets > 1 ? '，换一套用 ps_barterset {d:1}' : '') + '）；'
    + '要求：' + (lines.join('；') || '无条件')
    + '。把要交的货从库存挪到柜台用 ps_moveitem {from:"inv", i:N, to:"back"}；对方给的：' + String((conditions[0] as { offered?: string } | undefined)?.offered ?? '?');
}

async function infoDealerText(): Promise<string> {
  const i = await get('/info');
  if (i.present !== true) return '当前客人不是情报贩子。';
  return '情报贩子：买这条情报要 ' + String(i.cost ?? '?') + ' 信用点，现金 ' + String(i.cash ?? '?')
    + '，' + (i.canPay === true ? '付得起' : '付不起')
    + (i.introduced === true ? '' : '（还没正式介绍，可能要先把对话过完）')
    + '。要买就用 ps_accept；不买 ps_dismiss。';
}

async function dialogDrain(maxSteps = 40): Promise<string | null> {
  for (let s = 0; s < maxSteps; s++) {
    const d = await get('/dialog');
    if (d.active !== true) return null;
    const ch = (d.choices as { i: number; text: string }[] | undefined) ?? [];
    if (ch.length) return '对话里需要选：' + ch.map(c => c.i + '=' + c.text).join('；') + '。用 ps_choose {i:N} 选，选完再 ps_serve 继续。';
    await act('/advance');
    await sleep(700);
  }
  return null;
}

function dialogLine(d: { text?: string; clientText?: string; playerText?: string; secText?: string }): string {
  const clean = (v: unknown) => String(v ?? '').replace(/<[^>]*>/g, '').trim();
  const parts: string[] = [];
  const add = (label: string, v: unknown) => {
    const t = clean(v);
    if (t && !parts.some(x => x.endsWith(t) || x === t)) parts.push(label + t);
  };
  add('客人：', d.clientText);
  add('我方：', d.playerText);
  add('旁白：', d.secText);
  if (!parts.length) { const t = clean(d.text); if (t) parts.push(t); }
  return parts.join(' ');
}

async function shootAug(name: string): Promise<string> {
  await act('/aim');
  await sleep(1600);
  const before = await get('/shooting');
  if (before.canShoot !== true) {
    await act('/unaim');
    await sleep(600);
    return '伪人 ' + name + ' 面前枪的状态不对（canShoot=false，isShot=' + String(before.isShot ?? '?') + '）——上一次射击还没结算完，没开火。等结算完（ps_serve / ps_advance 继续）再来，期间别 ps_dismiss。';
  }
  await act('/shoot');
  for (let i = 0; i < 45; i++) {
    await sleep(1200);
    const choice = await dialogDrain(8);
    if (choice) return '已对 ' + name + ' 开火。' + choice;
    const sh = await get('/shooting');
    const st = await get('/state');
    const c = st.client as { id?: string } | null;
    const lock = Number(sh.lockBell ?? 0);
    const shootout = sh.shootout === true;
    if (!c && lock === 0 && !shootout) return '伪人 ' + name + ' 已击毙，结算完成，可以继续 ps_serve。';
  }
  return '已对 ' + name + ' 开火，但结算还没结束（可能还有保安对话没走完）。用 ps_serve / ps_advance 继续；结算完成前别 ps_dismiss。';
}

async function ensureOnline(): Promise<void> {
  const ping = await get('/ping');
  if (isOffline(ping)) {
    throw new Error('ShopBridge 没响应（127.0.0.1:17890）。确认游戏在运行、模组已启用。');
  }
}

const declarations = [
  {
    name: 'ps_state',
    description: '读取当前店铺状态：现金、天数、在店客人、议价台物品、可售清单、卷帘与当日进度。',
    summary: { zh: '看一眼店里现在什么情况。', en: 'Read the current shop state.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_client',
    description: '读当前客人画像：名字、id、想买的品类(buyTags)、点名要的货(buyIds)、不收的货、能否举报、是否伪人(isAug)。',
    summary: { zh: '认人：这位客人要什么、是不是伪人。', en: 'Identify the current customer and their request.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_items',
    description: '列出各区里所有物品的 id 与中文名，用来把菜单上看不懂的货翻译成可用的 id。',
    summary: { zh: '查货的 id：中文名对不上 id 就用它。', en: 'List item ids and names.' },
    tags: ['read'] as const,
    parameters: {
      type: 'object' as const,
      properties: { q: { type: 'string' as const, description: '按名字或 id 过滤，可留空' } },
      required: [] as string[],
    },
  },
  {
    name: 'ps_showcase',
    description: '读橱窗内容。橱窗用来展示货物与霓虹灯牌以吸引买家卖家，不是谈判柜台。',
    summary: { zh: '看橱窗里摆了哪些货和灯牌。', en: 'Read what is on display.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_tags',
    description: '列出各区每件货的品类标签（FOOD/HOUSEHOLD/MEDICAL/MATERIAL/ENERGY_CELL 等），和客人 buyTags 是同一套字符串。想知道某件货能卖给谁就用它。',
    summary: { zh: '看每件货属于什么品类。', en: 'List item category tags.' },
    tags: ['read'] as const,
    parameters: {
      type: 'object' as const,
      properties: { tag: { type: 'string' as const, description: '只显示含此标签的货，可留空' } },
      required: [] as string[],
    },
  },
  {
    name: 'ps_stock_for_client',
    description: '按当前客人的 buyTags 自动挑货：把主库存/橱窗里属于它想要品类的货摆到谈判柜台，并把不需要的收回橱窗。售货前用它代替瞎摆。',
    summary: { zh: '按客人要的品类自动配货上柜台。', en: 'Stock the counter by the customer tags.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_stock',
    description: '把货物或灯牌摆进橱窗。参数 items 是物品 id 列表（如 ["sign_food","processed_meat"]），source 默认从主库存取货。',
    summary: { zh: '把货和灯牌摆上橱窗。', en: 'Put goods and neon signs on display.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        items: { type: 'array' as const, items: { type: 'string' as const }, description: '物品 id 列表' },
        source: { type: 'string' as const, description: '从哪个区域取货：inv(主库存,默认)、back(柜台)、front(客人摆出的货)' },
      },
      required: ['items'],
    },
  },
  {
    name: 'ps_serve',
    description: '接待下一位客人（自己按铃）：按铃 → 读身份和意图(intent) → 伪人开枪 / 买家就把对得上品类的货配齐卖掉。对既买又卖的双向客人，会把买卖两边分开：先把我们的货卖给他，再把『对方还带卖』的清单报回来，由你用 ps_buy_one/ps_buy_wholesale 决定买不买（不再一口气全收），处理完 ps_dismiss。剩余客人 clientsLeft=0 时不会按铃。店里已有客人时会拒绝再按铃。',
    summary: { zh: '接待下一位客人，自动判断买卖与伪人。', en: 'Serve the next customer, handling buyers, sellers and impostors.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        shootImpostors: { type: 'boolean' as const, description: '遇到伪人是否开枪，默认 true' },
        acceptWholesale: { type: 'boolean' as const, description: '遇到卖家是否接受批发，默认 true' },
      },
      required: [] as string[],
    },
  },
  {
    name: 'ps_pages',
    description: '看卖家带来的物品分成了几页、现在第几页，并列出当前页（front）的货和全部页里的货名。带 d 就翻页（d=1 下一页，-1 上一页）。博士/大卖家一次带好几页货时用。',
    summary: { zh: '翻看卖家带来的多页货。', en: 'Browse the seller item pages.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: { d: { type: 'number' as const, description: '翻页偏移：1 或 -1；不给就是只看' } }, required: [] as string[] },
  },
  {
    name: 'ps_barter',
    description: '看当前以物易物报价：对方要什么（条件 id/tag、库存里能对上的候选）、给了什么、条件是否满足。把要交的货用 ps_moveitem 放到柜台，再 ps_accept。',
    summary: { zh: '看以物易物要什么。', en: 'Read the barter offer.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_barterset',
    description: '换一套以物易物报价（有多套时）。给 d=1 或 -1 往后/往前翻。',
    summary: { zh: '换一套以物易物报价。', en: 'Cycle barter offer sets.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: { d: { type: 'number' as const, description: '偏移，默认 1' } }, required: [] as string[] },
  },
  {
    name: 'ps_info',
    description: '看情贩子这条情报的价格：费用、现金、付不付得起；想买就 ps_accept（会扣钱），不买 ps_dismiss。',
    summary: { zh: '看情报贩子的价格。', en: 'Read the information dealer price.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_accept',
    description: '按下界面的主要按钮：接受报价（以物易物成交 / 买情报 / 接受交易报价）。用之前先确认条件满足（ps_barter / ps_info）。',
    summary: { zh: '接受当前报价。', en: 'Accept the current offer.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_moveitem',
    description: '把某件货从一个区域挪到另一个区域（inv/showcase/back/front）。以物易物时把要交的货挪到 back 柜台，或把不要的退回。',
    summary: { zh: '在区域间挪一件货。', en: 'Move one item between regions.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        from: { type: 'string' as const, description: '来源区域，默认 inv' },
        i: { type: 'number' as const, description: '来源区域下标' },
        to: { type: 'string' as const, description: '目标区域，默认 back' },
      },
      required: ['i'],
    },
  },
  {
    name: 'ps_events',
    description: '列出当前生效的店铺事件及其价格影响（如“供水危机 +50%”）。物品条目上的 [事件「…」…] 就是这些。',
    summary: { zh: '看当前影响价格的事件。', en: 'List active price events.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_bargains',
    description: '看现在能怎么讲价：可用类型（给顾客打折/抬价/要求卖家降价/要求加价/勒索/威胁伪人）、可选幅度、成功率和对方直接走人的概率。',
    summary: { zh: '看能怎么讲价、成功率多少。', en: 'List bargain options and odds.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_bargain',
    description: '讲价：t=0 给顾客打折(Discount)、1 抬价(Markup)、2 给卖家加价(BuyingMarkup)、3 要求卖家降价(BuyingDiscount)、4 勒索(Blackmail)、5 威胁伪人(Threaten)；p 是百分比（0/1/2/3 需要）。先用 ps_bargains 看可用性和成功率。',
    summary: { zh: '讲价。', en: 'Make a bargain offer.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        t: { type: 'number' as const, description: '0 折扣 1 抬价 2 买加价 3 买降价 4 勒索 5 威胁' },
        p: { type: 'number' as const, description: '百分比' },
      },
      required: ['t'],
    },
  },
  {
    name: 'ps_faucet',
    description: '看水龙头当前给什么水（沟渠水/铁锈水）以及能不能切换；带 toggle:true 切到另一种。',
    summary: { zh: '看/切换水龙头水源。', en: 'Read or toggle the faucet water source.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: { toggle: { type: 'boolean' as const, description: 'true 则切换一次' } }, required: [] as string[] },
  },
  {
    name: 'ps_tankexpand',
    description: '给储水罐扩容：tankK/tankI 是储水罐位置，matK/matI 是材料（废金属或金属锭）。',
    summary: { zh: '储水罐扩容。', en: 'Expand the water tank with a material.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: { tankK: { type: 'string' as const }, tankI: { type: 'number' as const }, matK: { type: 'string' as const }, matI: { type: 'number' as const } }, required: ['tankI', 'matI'] },
  },
  {
    name: 'ps_dismiss',
    description: '送走当前客人（红叉）。ps_serve 只报卖家货、不再自动买；看完货不买或买完想结束，就调它。对话/剧情进行中会拒绝（force:true 可强制）。',
    summary: { zh: '送走当前客人。', en: 'Dismiss the current customer.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: { force: { type: 'boolean' as const, description: '强制送走（即使是剧情对话中也送）' } }, required: [] as string[] },
  },
  {
    name: 'ps_counter',
    description: '把橱窗里的货物挪到谈判柜台（灯牌与证书不动），或 action=back 把柜台没卖掉的货收回橱窗。成交前才需要挪上柜台。',
    summary: { zh: '把货摆上柜台 / 收回橱窗。', en: 'Move goods between showcase and counter.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { action: { type: 'string' as const, description: 'to_counter(默认) / back' } },
      required: [] as string[],
    },
  },
  {
    name: 'ps_sellable',
    description: '像需求高亮一样列出现有的货里哪些能卖给当前客人：逐件标出区域/下标、可卖与违禁标记；也会给出治安风险提示。卖之前先看它。',
    summary: { zh: '列出哪些货能卖给这位客人。', en: 'List items sellable to this customer.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_sell_all',
    description: '把柜台上客人想买的货全部卖出（等价于点界面上的「出售N物品」）。',
    summary: { zh: '把台上的货卖给客人。', en: 'Sell everything on the counter that the customer wants.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_buy_wholesale',
    description: '接受当前卖家的整车批发（等价于点「接受批发」）。补给运输员的货默认不买（确实要买加 force:true）。',
    summary: { zh: '整批收下卖家的货。', en: 'Take the whole wholesale lot.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: { force: { type: 'boolean' as const, description: '强制购买（无视补给运输员的过滤）' } }, required: [] as string[] },
  },
  {
    name: 'ps_buy_one',
    description: '只买客人的某一件货：先把柜台清空，只把 front 里第 index 件挪上谈判台，再点收购。用来逐件比价，免得不小心整车买下买不起。补给运输员的货默认不买（确实要买加 force:true）。',
    summary: { zh: '逐件挑货买一件。', en: 'Buy a single item from the seller.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { index: { type: 'number' as const, description: 'front 里的下标，从 0 开始；先用 ps_items 看清单' }, force: { type: 'boolean' as const, description: '强制购买（无视补给运输员的过滤）' } },
      required: ['index'],
    },
  },
  {
    name: 'ps_services',
    description: '列出可选的夜间服务（保险、清洁、盘查预警、善后人等）：是否已解锁、当日是否启用、单价。',
    summary: { zh: '看今晚能买哪些服务。', en: 'List night services.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_service',
    description: '开关一项夜间服务。要在打烊后、睡觉前调用，费用计入当晚结算。',
    summary: { zh: '开关夜间服务。', en: 'Toggle a night service.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        id: { type: 'string' as const, description: '服务 id，如 INSURANCE_SERVICE / JANITORIAL_SERVICE / POWER_SERVICE' },
        on: { type: 'boolean' as const, description: 'true 开启、false 关闭' },
      },
      required: ['id'],
    },
  },
  {
    name: 'ps_appraise',
    description: '鉴定谈判台上那件物品的真实价值（等同于用放大镜看），并给出售价建议与手续费档位。',
    summary: { zh: '用放大镜看这件货值多少。', en: 'Appraise the item on the counter.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_estimate',
    description: '向客人报出鉴定估价。估价越接近真实价值，手续费加成越高（完美 +15%）。',
    summary: { zh: '把估价报给客人。', en: 'Give the customer an appraisal estimate.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { value: { type: 'number' as const, description: '估价数值' } },
      required: ['value'],
    },
  },
  {
    name: 'ps_shooting',
    description: '看枪械/枪击结算状态：shootingMode、isShot、canShoot、lockBell（铃铛锁定计数）、shootout、arrested。按铃没反应时查它。',
    summary: { zh: '看枪和结算状态。', en: 'Read shooting state.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_shoot',
    description: '对当前客人举枪并开火。只对伪人(isAug)或通缉犯使用，误杀平民会扣声望。',
    summary: { zh: '瞄准并开枪。', en: 'Aim and fire.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_report',
    description: '按治安报警器举报当前客人（通缉犯可换赏金，但举报过的固定 NPC 不会再出现）。',
    summary: { zh: '按报警器举报。', en: 'Report the customer to security.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_shutter',
    description: '开关卷帘门。开门营业或关店都走这里。',
    summary: { zh: '开卷帘或关卷帘。', en: 'Open or close the shutter.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { open: { type: 'boolean' as const, description: 'true 开、false 关' } },
      required: ['open'],
    },
  },
  {
    name: 'ps_texts',
    description: '读当前屏幕上所有文字：对话、菜单、报告都能看。想确认客人说了什么、界面弹出了什么用它。',
    summary: { zh: '看屏幕上写了什么。', en: 'Read on-screen text.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_phone',
    description: '打开墙上的电话。打开后用 ps_texts 看菜单，或 ps_dial 拨号。',
    summary: { zh: '打开电话。', en: 'Open the phone.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_dial',
    description: '按号码拨电话：会逐个点数字键再等接通，接通后返回对方说的话。已知号码见 ps_numbers。',
    summary: { zh: '拨号打电话。', en: 'Dial a phone number.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { number: { type: 'string' as const, description: '号码，例如 51189（奥丁）或 8376（王尔德）' } },
      required: ['number'],
    },
  },
  {
    name: 'ps_numbers',
    description: '列出已知电话号码：王尔德(技术树)、奥丁、矿业、药剂、化学、革命商人。',
    summary: { zh: '看已知电话号码。', en: 'List known phone numbers.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_tech',
    description: '列出王尔德服务（科技树）全部升级：id、标题、价格、是否已解锁、前置是否满足、买不买得起。',
    summary: { zh: '看科技树有什么可买。', en: 'List tech tree upgrades.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_buy_tech',
    description: '买一项科技树升级（先查前置和价格，会真扣钱）。',
    summary: { zh: '买一项升级。', en: 'Buy a tech upgrade.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { id: { type: 'string' as const, description: '升级 id，如 SEC_GRACE / WILD_FIXER / POWER_HIJACK' } },
      required: ['id'],
    },
  },
  {
    name: 'ps_calendar',
    description: '打开店里的日历，能看到房租到期、当前事件；打开后用 ps_texts 读内容。',
    summary: { zh: '看日历和事件。', en: 'Open the calendar.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_water',
    description: '读某个区域里那件容器中的水：体积、容量、纯净度、各项成分。做水生意时用它对比净化前后。',
    summary: { zh: '看这罐水多干净。', en: 'Read water purity.' },
    tags: ['read'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        k: { type: 'string' as const, description: '区域，默认 back(柜台)' },
        i: { type: 'number' as const, description: '该区域里的下标，先用 ps_items 看' },
      },
      required: ['i'],
    },
  },
  {
    name: 'ps_tablet',
    description: '自动从 inv/back 找一片净水药片（water_tablet）丢进指定容器，会消耗药片。药片清微生物、化学污染物和有机废物，清不掉重金属与矿物。',
    summary: { zh: '丢一片净水药片。', en: 'Add a purification tablet.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        k: { type: 'string' as const, description: '区域，默认 back' },
        i: { type: 'number' as const, description: '水罐下标' },
      },
      required: ['i'],
    },
  },
  {
    name: 'ps_lamp',
    description: '设置霓虹灯牌瞄准的卖家类型：foodThief(食物)、pettyThief(日用品)、thief(通用)。灯牌要摆在橱窗里才起作用。',
    summary: { zh: '把灯牌调成要招的那类卖家。', en: 'Aim a neon sign at a seller type.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        i: { type: 'number' as const, description: '橱窗里灯牌的下标' },
        target: { type: 'string' as const, description: 'foodThief / pettyThief / thief' },
      },
      required: ['i', 'target'],
    },
  },
  {
    name: 'ps_rep',
    description: '读五个派系的声望：下层区、上层区、治安部、黑市、革命军（strength/influence）。',
    summary: { zh: '看各派系声望。', en: 'Read faction reputation.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_check',
    description: '查真假：kind=injector 查免疫宁注射器（厂商/型号/异常），kind=cigarette 查海明威香烟（封签/标志/字形/盒型异常）。没有任何 issue 就是正品。',
    summary: { zh: '验货真假：注射器或香烟。', en: 'Check whether an item is counterfeit.' },
    tags: ['read'] as const,
    parameters: {
      type: 'object' as const,
      properties: { kind: { type: 'string' as const, description: 'injector 或 cigarette' } },
      required: ['kind'],
    },
  },
  {
    name: 'ps_machines',
    description: '列出店里已登记的机器（序号+名字），可选 m 参数时同时列出这台机器的槽位类型与内容。',
    summary: { zh: '看有哪些机器、槽里有什么。', en: 'List machines and their slots.' },
    tags: ['read'] as const,
    parameters: {
      type: 'object' as const,
      properties: { m: { type: 'number' as const, description: '机器序号，给了就查它的槽位' } },
      required: [] as string[],
    },
  },
  {
    name: 'ps_move',
    description: '在机器槽之间搬东西（跨机器也行）。from/to 是机器序号，fs/ts 是槽序号。',
    summary: { zh: '把东西从一个槽搬到另一个槽。', en: 'Move an item between machine slots.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        from: { type: 'number' as const, description: '源机器序号' },
        fs: { type: 'number' as const, description: '源槽序号' },
        to: { type: 'number' as const, description: '目标机器序号' },
        ts: { type: 'number' as const, description: '目标槽序号' },
      },
      required: ['from', 'fs', 'to', 'ts'],
    },
  },
  {
    name: 'ps_blend',
    description: '搅拌机打碎：把原料网格的东西打进容器。m 是搅拌机序号，grid 默认 1（原料），slot 默认 2（容器）。',
    summary: { zh: '按搅拌机的启动。', en: 'Run the blender.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        m: { type: 'number' as const, description: '搅拌机序号' },
        grid: { type: 'number' as const, description: '原料槽序号，默认 1' },
        slot: { type: 'number' as const, description: '容器槽序号，默认 2' },
      },
      required: ['m'],
    },
  },
  {
    name: 'ps_pour',
    description: '把主库存里第 i 件容器里的液体全倒进机器 m 槽 s 里的容器（一次倒空整瓶）。',
    summary: { zh: '倒液体进机器里的容器。', en: 'Pour liquids into a container on a machine.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        i: { type: 'number' as const, description: '主库存里源物品的下标' },
        m: { type: 'number' as const, description: '机器序号' },
        s: { type: 'number' as const, description: '机器槽序号' },
      },
      required: ['i', 'm', 's'],
    },
  },
  {
    name: 'ps_boost',
    description: '给机器用一次性涡轮增压（蒸发器整晚的活立刻干完）。',
    summary: { zh: '让机器立刻干完。', en: 'Boost a machine to finish instantly.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: { m: { type: 'number' as const, description: '机器序号' } },
      required: ['m'],
    },
  },
  {
    name: 'ps_press',
    description: '成型机压片：先选中配方再点输出。recipe 例如 dream_dust；m 是成型机序号，cs 容器槽默认 1，og 产出槽默认 2。',
    summary: { zh: '压成成品（如梦尘）。', en: 'Press the product (e.g. dream dust).' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        m: { type: 'number' as const, description: '成型机序号' },
        recipe: { type: 'string' as const, description: '配方 id，如 dream_dust' },
        cs: { type: 'number' as const, description: '容器槽，默认 1' },
        og: { type: 'number' as const, description: '产出槽，默认 2' },
      },
      required: ['m', 'recipe'],
    },
  },
  {
    name: 'ps_recipes',
    description: '列出成型机可用的全部配方 id。',
    summary: { zh: '看成型机有哪些配方。', en: 'List finisher recipes.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_inspect',
    description: '验一件货真假：标的物品必须带「可检查」标签。主库存没有放大镜就不能验；验出问题就是假货。返回是否可检查、问题项、有没有放大镜。',
    summary: { zh: '用放大镜验货真假。', en: 'Inspect an item for authenticity.' },
    tags: ['read'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        k: { type: 'string' as const, description: '区域，默认 back' },
        i: { type: 'number' as const, description: '该区域里的下标' },
      },
      required: ['i'],
    },
  },
  {
    name: 'ps_dialog',
    description: '看当前对话状态：是否在进行、有没有选项、是不是等着点击继续。导师/剧情 NPC 的长对话先用它或 ps_serve 推进。',
    summary: { zh: '看当前对话和选项。', en: 'Read the current dialogue.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_advance',
    description: '推进对话（点一下继续）。没有选项的长对话用这个一句句过；有选项时用 ps_choose。',
    summary: { zh: '推进对话。', en: 'Advance the dialogue.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_choices',
    description: '列出当前对话的选项（电话里对方问的问题、要不要让谁来、订购什么），带文字和编号。回复用 ps_choose。',
    summary: { zh: '看对话里能怎么回答。', en: 'List dialogue choices.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_choose',
    description: '选择对话选项：给 text（包含几个字即可）或给 i（ps_choices 里显示的按钮编号）。选完会把对方的新话和新选项一起带回来。',
    summary: { zh: '回答对话选项。', en: 'Pick a dialogue choice.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        text: { type: 'string' as const, description: '选项文字的一部分' },
        i: { type: 'number' as const, description: '按钮编号（ps_choices 输出的 i=）' },
      },
      required: [] as string[],
    },
  },
  {
    name: 'ps_containers',
    description: '列出店里所有可打开的容器（储藏区、背包、腰包、箱子）：编号、主人名字、里面每件货的下标/id/名字和违禁/赃物标记。客人要的货在容器里时用它。',
    summary: { zh: '看储藏区/背包里有什么。', en: 'List openable containers and contents.' },
    tags: ['read'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_takeout',
    description: '从容器里取出一件货放到商铺区域（默认主库存 inv，也可 showcase / back），让客人要的货能从储藏区/背包里拿出来卖。',
    summary: { zh: '把容器里的货拿出来。', en: 'Take an item out of a container.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        c: { type: 'number' as const, description: '容器编号，来自 ps_containers' },
        i: { type: 'number' as const, description: '容器里那件货的下标' },
        to: { type: 'string' as const, description: '放到哪：inv(默认) / showcase / back' },
      },
      required: ['c', 'i'],
    },
  },
  {
    name: 'ps_day_end',
    description: '关店并睡觉，结束这一天。会自动关卷帘、按床、等「第N天」变化，并关掉随后的夜间报告弹窗。一天只调一次。',
    summary: { zh: '收工睡觉，进入下一天。', en: 'Close up and sleep into the next day.' },
    tags: ['write'] as const,
    parameters: { type: 'object' as const, properties: {}, required: [] as string[] },
  },
  {
    name: 'ps_go_out',
    description: '关店后出门。第一步带 id 出门（dumping_ground 垃圾场 / commissary 配给站 / dr_jackson 博士），第二步 action=scavenge 拾荒，第三步 action=return 回店。不带 action 就是出门。',
    summary: { zh: '出门、拾荒、回店。', en: 'Go out, scavenge, come back.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        id: { type: 'string' as const, description: '目的地：dumping_ground / commissary / dr_jackson' },
        action: { type: 'string' as const, description: 'go(默认) / scavenge / return' },
        times: { type: 'number' as const, description: '拾荒次数，默认用完全部尝试次数' },
      },
      required: [] as string[],
    },
  },
  {
    name: 'ps_item',
    description: '通用物品/子库存工具。action=read（默认）：给 m 读捕获物品（可选 s 槽），或给 k+i 读区域物品完整状态（含生物摘要）；action=find：按 q 登记店里物品，返回捕获序号；action=sub：读捕获物品 m 的第 child 个子库存；action=children：读捕获物品 m 的全部子库存；action=put：把区域 k#i 放进捕获物品 m 的第 child 个子库存；action=take：把子库存第 i 件取到 to（默认 inv）；action=putin：把区域 k#i 放进容器 c（ps_containers 编号）；action=dmtake：把捕获物品 i 取到 to；action=moveout：把机器 m 槽 s 的东西搬到容器 c。',
    summary: { zh: '看物品详情 / 搬进搬出子库存。', en: 'Inspect items and move items in or out of sub-inventories.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'read(默认) / find / sub / children / put / take / putin / dmtake / moveout' },
        q: { type: 'string' as const, description: 'find 用的物品 id' },
        m: { type: 'number' as const, description: '捕获物品序号' },
        s: { type: 'number' as const, description: 'read 时的槽位（可选）' },
        k: { type: 'string' as const, description: '区域：inv / back / showcase / front / drain 等' },
        i: { type: 'number' as const, description: '区域里的物品下标；take 时是子库存里的下标；putin 时是源区域下标' },
        child: { type: 'number' as const, description: '子库存序号，来自 ps_machine read 或 ps_farm read 的 child/gridChild/tankChild' },
        to: { type: 'string' as const, description: 'take 的目标区域，默认 inv' },
        c: { type: 'number' as const, description: 'putin 的容器编号，来自 ps_containers' },
      },
      required: [],
    },
  },
  {
    name: 'ps_machine',
    description: '机器窗口与槽位工具。action=find：按 q 登记机器物品（返回捕获序号）；action=read：读捕获机器 m 的槽位和槽类型；action=open：打开捕获物品 m 的内容窗口；action=buttons：列当前机器按钮（mbuttons）和界面按钮（ui）；action=press：按机器按钮（text，或 button=mbuttons 里的 i）；action=uiclick：点界面按钮（button 或 text 完全匹配）；action=put：把区域 k#i 放进机器 m 槽 s；action=take：把机器 m 槽 s 取到 to；action=toggle：切换捕获物品 m（可选槽 s）或区域 k#i；action=close：关闭所有窗口。',
    summary: { zh: '开机器窗口、看槽位、按按钮、放取物品。', en: 'Machine windows, buttons, slots, and putting/taking items.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'find(默认?) / read / open / buttons / press / uiclick / put / take / toggle / close' },
        q: { type: 'string' as const, description: 'find 用的物品 id' },
        m: { type: 'number' as const, description: '捕获物品/机器序号' },
        s: { type: 'number' as const, description: '机器槽序号' },
        text: { type: 'string' as const, description: '要按的按钮文字（press / uiclick）' },
        button: { type: 'number' as const, description: 'mbuttons.i 或 ui.buttons[].index' },
        k: { type: 'string' as const, description: 'put/toggle 的源区域' },
        i: { type: 'number' as const, description: 'put/toggle 的区域物品下标' },
        to: { type: 'string' as const, description: 'take 的目标区域，默认 inv' },
      },
      required: [],
    },
  },
  {
    name: 'ps_use',
    description: '通用物品互动。action=on/check：把源物品用到目标上（useon；check 只检查 may/can）；源用 sk+si（区域）或 sk="dm"+si（捕获序号）；目标用 tk+ti（区域，或 tk="dm"+ti 捕获物品）或 tm+ts（机器槽）；action=activate：激活区域 k#i；action=toggle：切换捕获 m（可选 s）或区域 k#i；action=faucet：区域 k#i 接水龙头；action=filterinstall/filterremove：给捕获容器 m 装/取滤材（安装材料来自 k#i，取出到 to）；action=useitem：单击使用区域 k#i；action=subuse：对捕获 m 的第 child 个子库存第 i 件使用源物品；action=cageuse/rasuse：对笼/RAS 宿主 m 里第 i 件使用源物品；action=liq：倒液（源 sk#si → 目标 tk#ti 或机器槽 tm#ts）；action=dump：倒空区域 k#i 的容器；action=empty：倒空机器 m 槽 s 的容器。',
    summary: { zh: '使用物品、激活、切换、装滤芯。', en: 'Use items on targets, activate, toggle, faucet, filters.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'on / check / activate / toggle / faucet / filterinstall / filterremove / useitem / subuse / cageuse / rasuse / liq / dump / empty' },
        sk: { type: 'string' as const, description: '源区域，默认 inv；dm 表示捕获物品' },
        si: { type: 'number' as const, description: '源下标（捕获序号当 sk=dm）' },
        tk: { type: 'string' as const, description: '目标区域，默认 inv；dm 表示捕获物品' },
        ti: { type: 'number' as const, description: '目标下标（捕获序号当 tk=dm）' },
        tm: { type: 'number' as const, description: '目标机器捕获序号（用机器槽时）' },
        ts: { type: 'number' as const, description: '目标机器槽序号' },
        k: { type: 'string' as const, description: '区域（activate/toggle/faucet/filterinstall/useitem 等）' },
        i: { type: 'number' as const, description: '区域物品/子库存物品下标' },
        m: { type: 'number' as const, description: '捕获物品序号（toggle/filter/subuse/cageuse/rasuse）' },
        s: { type: 'number' as const, description: '槽位序号（toggle 的 m 用）' },
        to: { type: 'string' as const, description: 'filterremove 的目标区域，默认 inv' },
        child: { type: 'number' as const, description: 'subuse 的子库存序号' },
        check: { type: 'boolean' as const, description: 'true 时只检查，不执行（on/subuse/cageuse/rasuse/faucet）' },
      },
      required: ['action'],
    },
  },
  {
    name: 'ps_brew',
    description: '酿酒工具。action=state（默认）读酒瓶/催陈器 m 的发酵状态；action=start 开始发酵（force:true 跳过自检）；action=cycle 调 m 的夜间回调 days 次（酒瓶推进发酵/陈化，催陈器按电池陈化）。',
    summary: { zh: '看酿酒状态 / 开始发酵 / 推进发酵。', en: 'Read, start, or advance brewing.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'state(默认) / start / cycle' },
        m: { type: 'number' as const, description: '酒瓶或催陈器的捕获序号' },
        force: { type: 'boolean' as const, description: 'start 时跳过自检' },
        days: { type: 'number' as const, description: 'cycle 推进几夜，默认 1' },
      },
      required: ['m'],
    },
  },
  {
    name: 'ps_farm',
    description: '养殖/水产工具。kind=cage|ras|feed|butcher。action=read（默认）读宿主状态。cage：slotput（s=dispenser|butcher，材料在 k#i）、slotget、use（对笼内第 i 件用源物品 sk#si）。ras：slotput（s=water|dispenser|butcher）、slotget、filterput（过滤槽 s=0..3，滤材在 k#i）、filterget、use。feed：feedput（原料 k#i）、feedtake（原料序号 i）、blend、empty、target（percent 0-100）、auto（on=1|0）。butcher：set（page=cage|tank，key 设置名，value 值）、run、content、copy、paste、take（输出序号 i 取到 to）。',
    summary: { zh: '笼子、循环水、饲料分配器、自动屠宰机。', en: 'Cages, RAS, feed dispensers, auto butchers.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        kind: { type: 'string' as const, description: 'cage / ras / feed / butcher' },
        action: { type: 'string' as const, description: 'read / slotput / slotget / use / filterput / filterget / feedput / feedtake / blend / empty / target / auto / set / run / content / copy / paste / take' },
        m: { type: 'number' as const, description: '宿主捕获序号' },
        s: { type: 'string' as const, description: '命名槽位：dispenser / butcher / water；或过滤槽 0..3' },
        k: { type: 'string' as const, description: '区域（物品/滤材来源）' },
        i: { type: 'number' as const, description: '区域物品下标 / 子库存物品下标 / 输出托盘下标' },
        to: { type: 'string' as const, description: '取出的目标区域，默认 inv' },
        sk: { type: 'string' as const, description: 'use 的源区域，默认 inv' },
        si: { type: 'number' as const, description: 'use 的源下标' },
        check: { type: 'boolean' as const, description: 'use 只检查' },
        percent: { type: 'number' as const, description: 'feed target 的百分比' },
        on: { type: 'number' as const, description: 'feed auto：1 开 / 0 关' },
        page: { type: 'string' as const, description: 'butcher set 的页：cage / tank' },
        key: { type: 'string' as const, description: 'butcher set 的设置名（如 harvest / weightMin / ageMax / keepFemales）' },
        value: { type: 'string' as const, description: 'butcher set 的值' },
      },
      required: ['kind'],
    },
  },
  {
    name: 'ps_device',
    description: '其他设备。kind=reactor：action=read（默认）/spend（node 为升级节点 id）；kind=cassette：action=play|stop|prev|next；kind=vending：action=cash（取回现金）/apply（用区域 k#i 的材料升级机器 m 槽 s 的核心）；kind=hopper：action=read（默认）/set（order/keep/mode/filter/color/onAdd/onMove）/unlink；kind=printer：action=read（默认）/upgrade（m 打印机，材料 k#i）。',
    summary: { zh: '反应堆、磁带机、售货机、进料斗。', en: 'Reactor, cassette player, vending machine, hopper.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        kind: { type: 'string' as const, description: 'reactor / cassette / vending / hopper / printer' },
        action: { type: 'string' as const, description: '各设备见描述' },
        m: { type: 'number' as const, description: '机器/物品捕获序号' },
        node: { type: 'string' as const, description: '反应堆升级节点 id' },
        s: { type: 'number' as const, description: 'vending 核心槽序号' },
        k: { type: 'string' as const, description: 'vending 材料区域' },
        i: { type: 'number' as const, description: 'vending 材料下标' },
        order: { type: 'string' as const, description: 'hopper 顺序模式' },
        keep: { type: 'string' as const, description: 'hopper 保留数量' },
        mode: { type: 'string' as const, description: 'hopper 过滤模式' },
        filter: { type: 'string' as const, description: 'hopper 过滤列表，逗号分隔；空字符串清空；不传不改' },
        color: { type: 'string' as const, description: 'hopper 颜色编号' },
        onAdd: { type: 'string' as const, description: 'hopper onAdd 0/1' },
        onMove: { type: 'string' as const, description: 'hopper onMove 0/1' },
      },
      required: ['kind'],
    },
  },
  {
    name: 'ps_place',
    description: '网格摆放。action=pos：读 k#i 当前所占格子（minX..maxX、w/h）；action=at：把 k#i 放进区域 t 的坐标 x,y；action=adj：把 k#i 摆到区域 tk 第 ti 件旁边（side=any|right|left|top|bottom）。失败会回原位；移动后下标可能变化，重新用 ps_tags / ps_place pos 查。',
    summary: { zh: '看格子位置 / 精确摆放 / 摆到旁边。', en: 'Inspect grid position, place at coordinates, or place adjacent.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'pos / at / adj' },
        k: { type: 'string' as const, description: '源区域，默认 inv' },
        i: { type: 'number' as const, description: '源物品下标' },
        t: { type: 'string' as const, description: 'at 的目标区域，默认 inv' },
        x: { type: 'number' as const, description: '目标格 x' },
        y: { type: 'number' as const, description: '目标格 y' },
        tk: { type: 'string' as const, description: 'adj 的参照物所在区域，默认 inv' },
        ti: { type: 'number' as const, description: 'adj 的参照物下标' },
        side: { type: 'string' as const, description: 'any / right / left / top / bottom' },
      },
      required: ['action', 'i'],
    },
  },
  {
    name: 'ps_preset',
    description: '仓储管理器预设。m 是仓储管理器的捕获序号；省略时自动用 /find q=storage_coordinator 查找。action=list（默认）/open（打开管理器窗口）/new（name,key）/rename（preset,name）/delete（preset）/add（preset，item 捕获序号，或 k+i 区域物品）/remove（preset,idx）/bind（preset,key）/toggle（preset）。key 可写 F1 或数字 KeyCode。',
    summary: { zh: '编组：新建、加机器、绑快捷键、打开整组。', en: 'Storage coordinator presets: list, create, add items, bind, toggle.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'list / open / new / rename / delete / add / remove / bind / toggle' },
        m: { type: 'number' as const, description: '仓储管理器捕获序号，省略则自动查找' },
        preset: { type: 'number' as const, description: '预设下标' },
        name: { type: 'string' as const, description: '预设名称' },
        key: { type: 'string' as const, description: '快捷键，F1 / F2 / 数字 KeyCode' },
        item: { type: 'number' as const, description: 'add 的捕获物品序号' },
        k: { type: 'string' as const, description: 'add 的区域物品来源（没有 item 时用）' },
        i: { type: 'number' as const, description: 'add 的区域物品下标' },
        idx: { type: 'number' as const, description: 'remove 的物品下标' },
      },
      required: [],
    },
  },
  {
    name: 'ps_waterlab',
    description: '水质检测。action=test（默认）：用未使用的试纸测区域 k#i 的水（自动 find 试纸，试纸窗口会打开），返回水数据；action=scan：用捕获序号 m 的扫描仪（化学光谱仪/水质扫描仪）扫描区域 k#i 的水。测完可用 ps_water 读纯度和成分。',
    summary: { zh: '测水：试纸或扫描仪。', en: 'Test water with a strip or scanner.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'test(默认) / scan' },
        k: { type: 'string' as const, description: '水容器所在区域，默认 inv' },
        i: { type: 'number' as const, description: '水容器下标' },
        m: { type: 'number' as const, description: 'scan 时扫描仪的捕获序号' },
      },
      required: ['i'],
    },
  },
  {
    name: 'ps_stash',
    description: '垃圾场/出门库存。action=read（默认）读隐蔽储物格和出门时的地面/背包；put 把区域 k#i 放进储物格；take 从储物格第 i 件取到 to（默认 inv）；restore 恢复/重建储物格；repair 用源物品 sk#si 修；afterhour 读门口袋/地面库存；move 把 afterhour 的 from 第 i 件挪到 to（如 ground→pocket1）。',
    summary: { zh: '垃圾场储物格和出门背包。', en: 'Scrapyard stash and after-hours inventory.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'read(默认) / put / take / restore / repair / afterhour / move' },
        k: { type: 'string' as const, description: 'put 的源区域，默认 inv' },
        i: { type: 'number' as const, description: '物品下标（put 源下标 / take 储物格下标 / move 源下标）' },
        to: { type: 'string' as const, description: '目标：take 的区域（默认 inv）/ move 的目标（默认 pocket1）' },
        sk: { type: 'string' as const, description: 'repair 的源区域，默认 inv' },
        si: { type: 'number' as const, description: 'repair 的源下标' },
        from: { type: 'string' as const, description: 'move 的源：ground / bag / backpack 等' },
      },
      required: [],
    },
  },
  {
    name: 'ps_ruined',
    description: '报废机器/废料工具。action=info（默认）读捕获机器 m（写详细日志并列出子库存）；use：对 m 机器第 g 网格（0 外部/1 内部/2 暗格）第 i 件使用工具 sk#si；act：同上但指定动作 a=screw|wirecut|wirespool|weld|pry|panel|card|dismantle|requestdismantle|activate|target|unstick；take：把第 g 网格第 i 件取到 to；compactor：把工具 sk#si 用在 tk#ti 上（废料压块机/零件整理器）。',
    summary: { zh: '拆报废机器、用废料工具。', en: 'Dismantle ruined machines and use scrap tools.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'info(默认) / use / act / take / compactor' },
        m: { type: 'number' as const, description: '报废机器捕获序号' },
        g: { type: 'number' as const, description: '网格：0 外部 / 1 内部 / 2 暗格' },
        i: { type: 'number' as const, description: '网格里的物品下标' },
        sk: { type: 'string' as const, description: '工具所在区域，默认 inv' },
        si: { type: 'number' as const, description: '工具下标' },
        a: { type: 'string' as const, description: 'act 的动作名' },
        to: { type: 'string' as const, description: 'take 的目标区域，默认 inv' },
        tk: { type: 'string' as const, description: 'compactor 的目标区域，默认 inv' },
        ti: { type: 'number' as const, description: 'compactor 的目标下标' },
      },
      required: [],
    },
  },
  {
    name: 'ps_gun',
    description: '枪械工具。action=read（默认）：读 k#i 或捕获 m 的枪；act：m 枪 + act=disassemble|lossless|refurbish|assemble|servicerepair + 材料 k#i；move：m 枪 + dir=in|out + k#i 模组（out 时 k 是目标区域）+ s 槽位；ammo：读弹药 m；ammoup：m 弹药复装机 + kind=speed|eff + 材料 k#i；offer：把 k#i 的枪拿去报价；order：读枪械订单。',
    summary: { zh: '枪械详情、改装、维修、弹药和订单。', en: 'Guns, mods, repairs, ammo, and gun orders.' },
    tags: ['write'] as const,
    parameters: {
      type: 'object' as const,
      properties: {
        action: { type: 'string' as const, description: 'read(默认) / act / move / ammo / ammoup / offer / order' },
        k: { type: 'string' as const, description: '物品/材料/目标区域，默认 inv' },
        i: { type: 'number' as const, description: '区域物品下标' },
        m: { type: 'number' as const, description: '枪/弹药/弹药复装机的捕获序号' },
        act: { type: 'string' as const, description: 'gunact 动作：disassemble / lossless / refurbish / assemble / servicerepair' },
        dir: { type: 'string' as const, description: 'gunmove 方向：in / out' },
        s: { type: 'number' as const, description: 'gunmove out 的槽位（默认 -1 自动找）' },
        kind: { type: 'string' as const, description: 'ammoup 类型：speed / eff' },
      },
      required: [],
    },
  },
] as const;

export const PROBABLY_STOLEN: WorldDefinition = {
  id: 'probablystolen',
  label: '深空当铺',
  defaults: () => ({ enabled: false }),
  describe: { tools: declarations as unknown as ToolDef[], events: [] },
  create() {
    const tools: ToolDef[] = declarations.map(({ summary: _s, ...tool }) => ({
      ...(tool as unknown as ToolDef),
      handler: async (args: Record<string, unknown>) => {
        try {
          switch (tool.name) {
            case 'ps_state': {
              await ensureOnline();
              const [state, guard] = await Promise.all([get('/state'), get('/guard')]);
              return { text: JSON.stringify({ state, guard }, null, 1) };
            }
            case 'ps_client': {
              await ensureOnline();
              let c = await get('/client');
              if (c.id) return { text: JSON.stringify(c, null, 1) };
              {
                const d0 = await get('/dialog');
                const dt0 = String(d0.text ?? '').trim();
                const cdt0 = String(d0.clientText ?? '').trim();
                if (d0.active === true && (dt0 || cdt0)) {
                  const ch0 = (d0.choices as { i: number; text: string; enabled?: boolean }[] | undefined) ?? [];
                  return {
                    text: '这位没有交易身份，是剧情/电话对话。' + (dt0 ? ' 当前对话：' + dt0 : '')
                      + (cdt0 && cdt0 !== dt0 ? ' 客人说：' + cdt0 : '')
                      + (ch0.length ? ' 选项：' + ch0.map(x => x.i + '=' + x.text + (x.enabled === false ? '（不可选）' : '')).join('；') + '（用 ps_choose）' : ' 用 ps_dialog / ps_advance 推进。'),
                  };
                }
              }
              // 游戏要等谈判被打开才会填 currentClientInstance，先点开再读。
              for (let i = 0; i < 5; i++) {
                if (c.arrived !== true) { await sleep(1500); c = await get('/client'); continue; }
                await act('/clientclick');
                await sleep(2000);
                c = await get('/client');
                if (c.id) return { text: JSON.stringify(c, null, 1) };
                await sleep(1500);
                c = await get('/client');
                if (c.id) return { text: JSON.stringify(c, null, 1) };
              }
              try {
                const d = await get('/dialog');
                const dt = String(d.text ?? '').trim();
                const dch = (d.choices as { i: number; text: string; enabled?: boolean }[] | undefined) ?? [];
                if (d.active === true || dt || dch.length) {
                  return {
                    text: '这位没有交易身份（arrived=' + String(c.arrived) + '，mono=' + String(c.mono) + '），是剧情/电话对话。'
                      + (dt ? ' 当前对话：' + dt : '')
                      + (d.clientText ? ' 客人说：' + String(d.clientText) : '')
                      + (d.playerText ? ' 我方：' + String(d.playerText) : '')
                      + (dch.length ? ' 选项：' + dch.map(x => x.i + '=' + x.text + (x.enabled === false ? '（不可选）' : '')).join('；') + '（用 ps_choose）' : ' 用 ps_dialog / ps_advance 推进。'),
                  };
                }
              } catch { }
              const w = await get('/wanted');
              return {
                text: '读不到客人身份（arrived=' + String(c.arrived) + '，mono=' + String(c.mono) + '）。'
                  + (w.visitedToday === true ? '今天来的是通缉犯『' + String(w.name) + '』，可 ps_report 或 ps_shoot。' : '')
                  + '也可能店里此刻没有客人——先 ps_state 看 store.arrived。',
                failed: true,
              };
            }
            case 'ps_items': {
              await ensureOnline();
              const regions = await get('/regions');
              const q = typeof args.q === 'string' ? args.q.trim().toLowerCase() : '';
              const rows: string[] = [];
              const table = (regions.regions ?? {}) as Record<string, { items?: { id: string; name: string }[] } | null>;
              for (const [region, value] of Object.entries(table)) {
                if (!value || !value.items) continue;
                for (const it of value.items) {
                  if (q && !it.id.toLowerCase().includes(q) && !String(it.name).toLowerCase().includes(q)) continue;
                  rows.push(region + ' | ' + it.id + ' | ' + it.name);
                }
              }
              return { text: rows.length ? rows.join(String.fromCharCode(10)) : '没有匹配的物品。' };
            }
            case 'ps_showcase': {
              await ensureOnline();
              return { text: JSON.stringify(await get('/showcase'), null, 1) };
            }
            case 'ps_tags': {
              await ensureOnline();
              const r = await get('/tags');
              const table = (r.regions ?? {}) as Record<string, TagItem[]>;
              const want = typeof args.tag === 'string' ? args.tag.trim().toUpperCase() : '';
              const rows: string[] = [];
              for (const [region, list] of Object.entries(table)) {
                for (const it of list) {
                  if (want && !matchesTags(it, [want])) continue;
                  rows.push(region + ' #' + it.i + ' | ' + it.id + ' | ' + it.name + ' | ' + allTypesOf(it).join(',')
                    + (isGoods(it) ? '' : ' [非卖品]') + itemFlags(it) + priceNotes(it));
                }
              }
              return { text: rows.length ? rows.join(String.fromCharCode(10)) : '没有匹配的货。' };
            }
            case 'ps_stock_for_client': {
              await ensureOnline();
              const c = await get('/client');
              if (!c.id) return { text: '现在没有在接待的客人，先 ps_serve 按铃。', failed: true };
              const want = ((c.buyTags as string[] | undefined) ?? []).map(t => t.toUpperCase());
              const wantIds = ((c.buyIds as string[] | undefined) ?? []);
              if (!want.length && !wantIds.length) return { text: '客人 ' + String(c.id) + ' 不买货（可能是卖家或通缉犯）。', failed: true };
              const budget = c.useBudget === true ? Number(c.budget ?? 0) : 0;
              const requireVariety = c.requireVariety === true;
              const security = clientIsSecurity(c);
              if (c.useBudget === true && budget <= 0) return { text: '客人预算为 0，没有货能卖给他。', failed: true };
              const put = await stockMatching(want, { budget, requireVariety, excludeContraband: security });
              await sleep(800);
              const st = await get('/state');
              const sellable = (st.sellable as unknown[] | undefined) ?? [];
              return {
                text: '客人要 ' + want.join('/') + '：摆上柜台 ' + put + ' 件，游戏判定可售 ' + sellable.length + ' 件。'
                  + (put > 0 && !sellable.length ? '可售仍为 0，试试 ps_buy_wholesale 或换品类。' : ''),
              };
            }
            case 'ps_stock': {
              await ensureOnline();
              const items = Array.isArray(args.items) ? (args.items as string[]) : [];
              if (!items.length) return { text: 'items 不能为空', failed: true };
              const source = typeof args.source === 'string' ? args.source : 'inv';
              const moved: string[] = [];
              for (const id of items) {
                const regions = await get('/regions');
                const region = (regions.regions as Record<string, { items?: { id: string }[] } | null> | undefined)?.[source];
                const list = region?.items ?? [];
                const key = id.trim();
                let idx = list.findIndex(x => x.id === key);
                if (idx < 0) idx = list.findIndex(x => String((x as { name?: string }).name ?? '').includes(key));
                if (idx < 0) {
                  const all = await get('/regions');
                  const table = (all.regions ?? {}) as Record<string, { items?: { id: string; name: string }[] } | null>;
                  const hint: string[] = [];
                  for (const v of Object.values(table)) {
                    for (const it of v?.items ?? []) hint.push(it.id + '=' + it.name);
                  }
                  moved.push(key + ':未找到（可用 ps_items 查；现有：' + hint.slice(0, 12).join('、') + '）');
                  continue;
                }
                const rr = await get('/tags');
                const tt = ((rr.regions ?? {}) as Record<string, TagItem[]>)[source]?.[idx];
                if (tt && !isGoods(tt)) {
                  moved.push(key + ':是非卖品（文件/工具），别当货摆橱窗');
                  continue;
                }
                if (tt && tt.stolen === true && Number(tt.heat ?? 0) > 0) {
                  moved.push(key + ':赃物，热度 ' + String(tt.heat) + '，先别摆橱窗（等热度归零或直接卖掉）');
                  continue;
                }
                if (tt && tt.contraband === true) {
                  moved.push(key + ':违禁品，别摆橱窗（会被盘查/惹麻烦）');
                  continue;
                }
                await act(`/regmove?from=${source}&i=${idx}&to=showcase`);
                moved.push(id);
                await sleep(600);
              }
              return { text: '已摆上橱窗：' + moved.join('、') };
            }
            case 'ps_serve': {
              await ensureOnline();
              const shootImpostors = args.shootImpostors !== false;
              const pre = await get('/state');
              const preStore = (pre.store as { clientsLeft?: number } | undefined) ?? {};
              const hadClient = !!(pre.client && (pre.client as { id?: string }).id);
              if (!hadClient) {
                if (typeof preStore.clientsLeft === 'number' && preStore.clientsLeft === 0) {
                  return { text: '今天的客人已经用完了（clientsLeft=0），别再按铃。可以关店睡觉。' };
                }
                await act('/ring');
                await sleep(4000);
              }
              let client = await get('/client');
              let id = String(client.id ?? '');
              let clickedClient = false;
              if (!hadClient) {
                // 等客人走到位再点：arrived 还没 true 时只等，不反复乱点
                for (let tries = 0; !id && tries < 24; tries++) {
                  if (client.arrived !== true) { await sleep(1500); client = await get('/client'); id = String(client.id ?? ''); continue; }
                  await sleep(1200);
                  client = await get('/client');
                  id = String(client.id ?? '');
                  if (id) break;
                  await act('/clientclick'); clickedClient = true;
                  await sleep(1500);
                  client = await get('/client');
                  id = String(client.id ?? '');
                }
                if (id && !clickedClient) { await act('/clientclick'); await sleep(2000); }
              }
              if (!id) {
                if (hadClient) return { text: '店里有客人但读不到身份（arrived=' + String(client.arrived) + '）。如果是剧情 NPC，用 ps_dialog / ps_advance 看对话。' };
                const stNow = await get('/state');
                const leftNow = Number(((stNow.store as { clientsLeft?: number } | undefined)?.clientsLeft) ?? 0);
                if (leftNow > 0) return { text: '按铃了，但客人还在来的路上/界面还没就绪（clientsLeft=' + leftNow + '，arrived=' + String(client.arrived) + '）。等几秒再 ps_serve 一次，不用重新按铃。' };
                return { text: '按铃后没等到客人（clientsLeft=0）。可以关店睡觉。' };
              }
              if (client.isAug === true) {
                if (!shootImpostors) return { text: '来的是伪人 ' + id + '，按要求没开枪。' };
                return { text: await shootAug(id) };
              }
              // 先把正在播的对话推进完；台词记下来，有选项就把整段台词和选项一起交回给 Coo。
              let dialogNote = '';
              {
                const said: string[] = [];
                for (let step = 0; step < 40; step++) {
                  const d = await get('/dialog');
                  if (d.active !== true) break;
                  const line = dialogLine(d);
                  if (line && said[said.length - 1] !== line) said.push(line);
                  const ch = (d.choices as { i: number; text: string; active?: boolean; enabled?: boolean }[] | undefined) ?? [];
                  if (ch.length) {
                    return { text: (said.length ? '对话内容：\n' + said.join('\n') + '\n' : '')
                      + '客人在对话里，需要选：' + ch.map(c => c.i + '=' + c.text + (c.enabled === false ? '（不可选）' : '')).join('；') + '。用 ps_choose {i:N} 选，选完再 ps_serve 继续。' };
                  }
                  await act('/advance');
                  await sleep(700);
                }
                if (said.length) dialogNote = '对话：\n' + said.join('\n') + '\n';
              }
              // 剧情/长对话还没结束：不要把客人当普通买卖送走
              {
                const dd = await get('/dialog');
                if (dd.active === true) {
                  if (dd.active === true) {
                  const ch = (dd.choices as { i: number; text: string }[] | undefined) ?? [];
                  const lineNow = dialogLine(dd);
                  if (ch.length) return { text: (lineNow ? '对话内容：\n' + lineNow + '\n' : '') + '客人在对话里，需要选：' + ch.map(c => c.i + '=' + c.text).join('；') + '。用 ps_choose {i:N} 选，选完再 ps_serve 继续。' };
                  return { text: (lineNow ? '对话内容：\n' + lineNow + '\n' : '') + '客人正在剧情/长对话里，还没结束。用 ps_dialog 看文本、ps_advance 推进，读完再 ps_serve。' };
                }
                }
              }
              const intent = Number(client.intent ?? 0);
              const intentName = String(client.intentName ?? '');
              const want = ((client.buyTags as string[] | undefined) ?? []).map(t => t.toUpperCase());
              const tagsNow = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>;
              const frontNow = tagsNow.front ?? [];
              // 意图：1 BUY=客人买我们的 2 SELL=客人卖给我们 3 SELLNBUY=双向 13 WHOLESALE
              const buyIdsAny = ((client.buyIds as string[] | undefined) ?? []);
              const buysFromUs = intent === 1 || intent === 3 || (intent === 0 && (want.length > 0 || buyIdsAny.length > 0));
              const sellsToUs = intent === 2 || intent === 3 || intent === 13 || (intent === 0 && frontNow.length > 0);
              const both = buysFromUs && sellsToUs;

              const sellerOffer = async (): Promise<string> => {
                const rr = await get('/tags');
                const items = ((rr.regions ?? {}) as Record<string, TagItem[]>).front ?? [];
                if (!items.length) return '';
                const magn = await magnifierPresent();
                const lines = items.map(it => '#' + it.i + ' ' + it.id + ' ' + it.name + ' 价值' + String(it.value ?? '?') + ' 要价' + String(it.price ?? '?') + itemFlags(it) + priceNotes(it));
                const warn = (items.some(x => x.inspectable === true) && !magn) ? '\n注意：有可检查物品但没有放大镜，按规矩不买这类。' : '';
                let pageHint = '';
                try {
                  const pg = await get('/pages');
                  const pc = Number(pg.pageCount ?? 1);
                  if (pg.present === true && pc > 1) {
                    pageHint = '\n对方共 ' + pc + ' 页物品，现在第 ' + (Number(pg.current ?? 0) + 1) + ' 页；ps_pages {d:1} 翻下一页，{-1} 翻上一页。';
                  }
                } catch { }
                return '对方还带卖（front）：' + lines.join('；') + '。'
                  + '逐件买用 ps_buy_one {index:N}，全收用 ps_buy_wholesale；不交易/处理完用 ps_dismiss 送走。' + warn + pageHint;
              };

              let soldText = '';
              if (buysFromUs) {
                const budget = client.useBudget === true ? Number(client.budget ?? 0) : 0;
                const requireVariety = client.requireVariety === true;
                const security = clientIsSecurity(client);
                if (client.useBudget === true && budget <= 0) {
                  let inDialog = false;
                  try { const dd0 = await get('/dialog'); inDialog = dd0.active === true || ((dd0.choices as unknown[] | undefined)?.length ?? 0) > 0; } catch { }
                  if (!both && !inDialog) { await act('/dismiss'); await sleep(1200); }
                  soldText = '客人 ' + id + ' 的预算是 0，没东西可卖。' + (inDialog ? '（正在剧情对话，没送走；用 ps_dialog/ps_advance）' : '');
                } else {
                  let state = await get('/state');
                  let sellable = (state.sellable as unknown[] | undefined) ?? [];
                  if (!sellable.length) {
                    // 只按客人要的品类配货，受预算、种类多样与违禁品约束；文件和工具不动。
                    const put = await stockMatching(want, { budget, requireVariety, excludeContraband: security });
                    if (put > 0) {
                      await sleep(1200);
                      state = await get('/state');
                      sellable = (state.sellable as unknown[] | undefined) ?? [];
                    }
                  }
                  if (!sellable.length) {
                    await goodsBackToShowcase();
                    if (!both) { await act('/dismiss'); await sleep(1200); }
                    const wantIds2 = ((client.buyIds as string[] | undefined) ?? []);
                    soldText = '客人 ' + id + ' 要的货库里没有（缺 ' + (want.join('/') || wantIds2.join('/') || '需求') + '）。';
                  } else {
                    let allowed = true;
                    const protect = args.protect !== false;
                    if (protect) {
                      const cash = Number((state.store as { cash?: number } | undefined)?.cash ?? 0);
                      const sellList = (state.sellable as { value?: number; offer?: number }[] | undefined) ?? [];
                      const sumVal = sellList.reduce((a, x) => a + Number((x as { value?: number; count?: number }).value ?? 0) * Number((x as { count?: number }).count ?? 1), 0);
                      const sumOffer = sellList.reduce((a, x) => a + Number(x.offer ?? 0), 0);
                      if (allowed && sumVal > 0 && sumOffer > 0 && sumOffer < sumVal * 0.9) {
                        allowed = false;
                        await goodsBackToShowcase();
                        soldText = '这批货他总共只给 ' + sumOffer + '（货值合计 ' + sumVal + '，不到九成），像清仓折扣/抄底价，先不卖（确实要卖加 protect:false）。';
                      }
                      const cur = state.item as { value?: number; id?: string } | null | undefined;
                      const offer = Number((state.negotiation as { offer?: number } | undefined)?.offer ?? 0);
                      const lowball = !!(cur && cur.value && offer > 0 && offer < cur.value * 0.7);
                      if (allowed && lowball && cash >= 200) {
                        allowed = false;
                        await goodsBackToShowcase();
                        soldText = '这位开价 ' + offer + '，不到市值 ' + cur?.value + ' 的七成，像同行抄底；现金 ' + cash + ' 够交租，先不卖（确实要卖就加 protect:false）。';
                      }
                      if (allowed && security) {
                        const tagTable = (await get('/tags')).regions as Record<string, { id: string; contraband?: boolean }[]> | undefined;
                        if ((tagTable?.back ?? []).some(x => x.contraband === true)) {
                          allowed = false;
                          await goodsBackToShowcase();
                          soldText = '来的是治安人员，柜台上还有违禁品，没卖（加 protect:false 可绕过）。';
                        }
                      }
                    }
                    if (allowed) {
                      await act('/sellall');
                      await sleep(3000);
                      const left = await goodsBackToShowcase();
                      soldText = '已把 ' + sellable.length + ' 件货卖给 ' + id + '，剩余 ' + left + ' 件收回橱窗。';
                    }
                    if (!both) { await act('/dismiss'); await sleep(1200); }
                  }
                }
              }

              if (sellsToUs) {
                const offer = await sellerOffer();
                const head = (dialogNote + soldText) ? dialogNote + (soldText ? soldText + '\n' : '') : '';
                return { text: head + (offer || ('卖家 ' + id + ' 没带能收的货；需要送走用 ps_dismiss。')) };
              }
              if (buysFromUs) return { text: dialogNote + soldText };
              if (intent === 6) return { text: dialogNote + await barterText() };
              if (intent === 10) return { text: dialogNote + await infoDealerText() };
              return { text: dialogNote + '客人 ' + id + ' 的意图是 ' + (intentName || String(intent)) + '，不是我这边能处理的买卖。看 ps_client / ps_texts，送走用 ps_dismiss。' };
            }
            case 'ps_pages': {
              await ensureOnline();
              const d = args.d === undefined ? 0 : Number(args.d);
              if (Number.isFinite(d) && d !== 0) {
                await act('/stockpage?d=' + d);
                await sleep(1500);
              }
              const info = await get('/pages');
              if (info.present !== true) return { text: '当前客人没有分页的卖家货。', failed: true };
              const ft = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>;
              const front = ft.front ?? [];
              const held = (info.held as { id: string; name: string }[] | undefined) ?? [];
              const lines = front.map(it => '#' + it.i + ' ' + it.id + ' ' + it.name + ' 价值' + String(it.value ?? '?') + ' 要价' + String(it.price ?? '?') + itemFlags(it) + priceNotes(it));
              const pgCount = Math.max(1, Number(info.pageCount ?? 1));
              return { text: '第 ' + (Number(info.current ?? 0) + 1) + '/' + pgCount + ' 页（翻页：ps_pages {d:1} / {d:-1}）。'
                + '当前页：' + (lines.join('；') || '空')
                + (pgCount > 1 ? '\n全部页里的货：' + held.map(x => x.id + ' ' + x.name).join('；') : '') };
            }
            case 'ps_barter': {
              await ensureOnline();
              return { text: await barterText() };
            }
            case 'ps_barterset': {
              await ensureOnline();
              const d = Number(args.d ?? 1);
              await act('/barterset?d=' + (Number.isFinite(d) ? d : 1));
              await sleep(1200);
              return { text: await barterText() };
            }
            case 'ps_info': {
              await ensureOnline();
              return { text: await infoDealerText() };
            }
            case 'ps_accept': {
              await ensureOnline();
              await act('/accept');
              await sleep(2500);
              const st = await get('/state');
              return { text: '已按接受。' + JSON.stringify(st).slice(0, 400) };
            }
            case 'ps_moveitem': {
              await ensureOnline();
              const from = String(args.from ?? 'inv');
              const i = Number(args.i);
              const to = String(args.to ?? 'back');
              await act('/regmove?from=' + from + '&i=' + i + '&to=' + to);
              await sleep(1000);
              return { text: '已把 ' + from + '[' + i + '] 挪到 ' + to + '。' };
            }
            case 'ps_events': {
              await ensureOnline();
              const r = await get('/events');
              const list = (r.events as { name: string; effect: string; shortage?: boolean; surplus?: boolean }[] | undefined) ?? [];
              if (!list.length) return { text: '现在没有影响价格的店铺事件。' };
              return { text: list.map(e => e.name + ' ' + e.effect + (e.shortage ? '（短缺）' : '') + (e.surplus ? '（过剩）' : '')).join(String.fromCharCode(10)) };
            }
            case 'ps_bargains': {
              await ensureOnline();
              const r = await get('/bargains');
              if (r.ok !== true) return { text: '讲价面板没准备好：' + String(r.error ?? '?'), failed: true };
              const av = (r.available as Record<string, boolean> | undefined) ?? {};
              const opts = (r.options as { type: number; name: string; percent: number; success: number; leave: number }[] | undefined) ?? [];
              const names: Record<string, string> = { discount: '给顾客打折', markup: '抬价', buyingMarkup: '给卖家加价', buyingDiscount: '要求卖家降价', blackmail: '勒索', threaten: '威胁伪人' };
              const lines = Object.entries(av).map(([k, v]) => (v ? '[可用] ' : '[不可用] ') + (names[k] ?? k));
              const optLines = opts.map(o => 't=' + o.type + ' ' + (names[o.name] ?? o.name) + ' ' + o.percent + '%：成功率 ' + o.success + '%，走人概率 ' + o.leave + '%');
              return { text: lines.join(String.fromCharCode(10)) + (optLines.length ? String.fromCharCode(10) + optLines.join(String.fromCharCode(10)) : '') };
            }
            case 'ps_bargain': {
              await ensureOnline();
              const t = Number(args.t ?? -1);
              const p = Number(args.p ?? 0);
              if (!Number.isFinite(t) || t < 0 || t > 5) return { text: 't 必须是 0..5', failed: true };
              await act('/bargaindo?t=' + t + '&p=' + (Number.isFinite(p) ? p : 0));
              await sleep(2500);
              const d = await get('/dialog');
              const ch = (d.choices as { i: number; text: string }[] | undefined) ?? [];
              return { text: '已发起讲价。' + (ch.length ? '有对话选项：' + ch.map(c => c.i + '=' + c.text).join('；') + '（用 ps_choose）' : '') };
            }
            case 'ps_dismiss': {
              await ensureOnline();
              try {
                const sh = await get('/shooting');
                if (sh.shootout === true || sh.arrested === true) {
                  return { text: '正在枪击/逮捕结算中，先别送走；用 ps_serve 或 ps_advance 把对话和结算走完，再 ps_dismiss。', failed: true };
                }
              } catch { }
              try {
                const dd0 = await get('/dialog');
                if ((dd0.active === true || ((dd0.choices as unknown[] | undefined)?.length ?? 0) > 0) && args.force !== true) {
                  return { text: '正在对话/剧情里，先别送走（会跳过没说完的对话、断掉剧情线）。用 ps_dialog 看文本、ps_advance 逐句推进、ps_choose 选；确实要强制送走加 force:true。', failed: true };
                }
              } catch { }
              await act('/dismiss');
              await sleep(1500);
              return { text: '已送走当前客人。' };
            }
            case 'ps_counter': {
              await ensureOnline();
              const back = args.action === 'back';
              let skipContraband = false;
              if (!back) {
                const c0 = await get('/client');
                skipContraband = !!c0.id && clientIsSecurity(c0);
              }
              const n = back ? await goodsBackToShowcase() : await goodsToCounter(skipContraband);
              const after = await regionTable();
              return {
                text: (back ? '收回橱窗 ' : '摆上柜台 ') + n + ' 件。柜台现有：'
                  + (after.back?.items ?? []).map(x => x.id).join('、') || '空',
              };
            }
            case 'ps_sellable': {
              await ensureOnline();
              const c = await get('/client');
              if (!c.id) return { text: '现在没有在接待的客人，先 ps_serve 按铃。', failed: true };
              const want = ((c.buyTags as string[] | undefined) ?? []).map(t => t.toUpperCase());
              const wantIds0 = ((c.buyIds as string[] | undefined) ?? []);
              if (!want.length && !wantIds0.length) return { text: '客人 ' + String(c.name ?? c.id) + ' 不买货（卖家或特殊客人）。', failed: true };
              const b = await get('/buyable');
              const rows: string[] = [];
              for (const it of ((b.items as BuyableItem[] | undefined) ?? [])) {
                if (it.buying !== true) continue;
                rows.push(it.region + ' #' + it.i + ' ' + it.id + ' ' + it.name + (it.contraband === true ? ' [违禁]' : '') + (it.stolen === true ? ' [赃物]' : '') + priceNotes(it));
              }
              const risk = (isSecurityClient(c) || c.isSecurity === true) ? '注意：这位是治安部，拒绝违禁品，别放上台。' : '';
              const variety = c.requireVariety === true ? '种类多样：不接受两件相同商品。' : '';
              const bgt = c.useBudget === true ? '客人预算 ' + String(c.budget) + '。' : '';
              const ctags = ((c.tags as string[] | undefined) ?? []);
              return {
                text: '客人 ' + String(c.name ?? c.id) + ' 要 ' + want.join('/') + '：' + (bgt) + (variety) + String.fromCharCode(10)
                  + (rows.length ? rows.join(String.fromCharCode(10)) : '库里没有对得上品类的货，去进货。')
                  + (risk ? String.fromCharCode(10) + risk : '')
                  + (ctags.length ? String.fromCharCode(10) + '客人标签：' + ctags.join('、') : ''),
              };
            }
            case 'ps_sell_all': {
              await ensureOnline();
              {
                const c = await get('/client');
                if (c.id && clientIsSecurity(c)) {
                  const tt = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>;
                  if ((tt.back ?? []).some(x => x.contraband === true)) {
                    await goodsBackToShowcase();
                    return { text: '这位是治安人员，柜台上还有违禁品，没卖。先用 ps_counter{action:"back"} 把违禁品收走。', failed: true };
                  }
                }
                const st0 = await get('/state');
                const sl = (st0.sellable as { value?: number; offer?: number }[] | undefined) ?? [];
                const sv = sl.reduce((a, x) => a + Number((x as { value?: number; count?: number }).value ?? 0) * Number((x as { count?: number }).count ?? 1), 0);
                const so = sl.reduce((a, x) => a + Number(x.offer ?? 0), 0);
                if (sl.length && sv > 0 && so > 0 && so < sv * 0.9) {
                  return { text: '柜台上这批货对方总共只给 ' + so + '，货值合计 ' + sv + '（不到九成），像清仓折扣/抄底价，先不卖。', failed: true };
                }
              }
              await act('/sellall');
              await sleep(3000);
              return { text: JSON.stringify(await get('/state'), null, 1) };
            }
            case 'ps_buy_wholesale': {
              await ensureOnline();
              {
                const tt = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>;
                const prob = await inspectableProblem([...(tt.front ?? []), ...(tt.back ?? [])]);
                if (prob) {
                  await act('/dismiss');
                  await sleep(1200);
                  return { text: prob + '。没买，已送走。', failed: true };
                }
              }
              let price = await wholesalePrice();
              if (price === null) {
                // 界面读不到就用 mod 给的 GetNegociatedValue 求和兜底
                const tt = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>;
                const lot = [...(tt.front ?? []), ...(tt.back ?? [])].filter(x => isGoods(x));
                if (lot.length) price = lot.reduce((sum, x) => sum + Number(x.price ?? x.value ?? 0), 0);
              }
              const cash0 = await cashNow();
              if (price === null) {
                return { text: '界面和物品数据里都读不到总价，不敢点收购。', failed: true };
              }
              if (price > cash0) {
                return { text: '整批要价 ' + price + '，现金只有 ' + cash0 + '，买不起，没有点头。想买其中某件用 ps_buy_one。', failed: true };
              }
              {
                const c0 = await get('/client');
                const cid0 = String(c0.id ?? '');
                if ((cid0 === 'supplier' || cid0 === 'supplierIntro') && args.force !== true) {
                  return { text: '对方是补给运输员（supplier）：东西又贵又没什么稀罕的，按规矩不买；确实要买加 force:true。', failed: true };
                }
              }
              const invBefore = await inventoryIds();
              const before = await get('/state');
              const btn = await clickByText('批发', '接受', '购买');
              if (!btn) {
                const all = await buttons();
                const dis = all.find(b => (b.text ?? '').includes('批发') || (b.text ?? '').includes('接受'));
                return { text: dis
                  ? ('批发按钮不可用（「' + (dis.text ?? '') + '」interactable=false，可能现金不够或没选货），没有硬点。')
                  : '当前界面没有批发按钮，可能没有卖家在。', failed: true };
              }
              await sleep(3500);
              const after = await get('/state');
              const b = Number((before.store as { cash?: number } | undefined)?.cash ?? 0);
              const a = Number((after.store as { cash?: number } | undefined)?.cash ?? 0);
              const stored = await counterToStorage();
              const report = await boughtReport(invBefore);
              return { text: '接受批发完成，花费 ' + (b - a) + '，余 ' + a + '，' + stored + ' 件货收进主库存。' + report };
            }
            case 'ps_buy_one': {
              await ensureOnline();
              const idx = Number(args.index ?? 0);
              const table = await regionTable();
              const front = table.front?.items ?? [];
              if (!Number.isInteger(idx) || idx < 0 || idx >= front.length) {
                return { text: 'front 里没有第 ' + idx + ' 件。现有：' + front.map((x, i) => i + '=' + x.id).join('、'), failed: true };
              }
              const target = front[idx];
              let targetPrice: number | null = null;
              let targetValue: number | null = null;
              {
                const tt = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>;
                const cand = (tt.front ?? []).find(x => x.id === target.id);
                if (cand) {
                  if (typeof cand.price === 'number') targetPrice = cand.price;
                  if (typeof cand.value === 'number') targetValue = cand.value;
                  const prob = await inspectableProblem([cand]);
                  if (prob) {
                    await act('/dismiss');
                    await sleep(1200);
                    return { text: prob + '。没买，已送走。', failed: true };
                  }
                }
              }
              await counterToStorage();
              await act('/regmove?from=front&i=' + idx + '&to=back');
              await sleep(1200);
              await act('/clientclick');
              await sleep(2000);
              // 先核对价钱再点收购：点完再查就已经成交了。
              let p1 = await wholesalePrice();
              if (p1 === null) p1 = targetPrice;
              const c1 = await cashNow();
              if (p1 === null) {
                await act('/regmove?from=back&i=0&to=front');
                return { text: '界面和物品数据里都读不到这件货的价格，不敢点收购（已把货放回 front）。', failed: true };
              }
              if (p1 > c1) {
                await act('/regmove?from=back&i=0&to=front');
                await act('/dismiss');
                await sleep(1500);
                return { text: '这件要 ' + p1 + '，现金只有 ' + c1 + '，买不起，没点收购（已把货放回）。', failed: true };
              }
              {
                const c0 = await get('/client');
                const cid0 = String(c0.id ?? '');
                if ((cid0 === 'supplier' || cid0 === 'supplierIntro') && args.force !== true) {
                  await act('/regmove?from=back&i=0&to=front');
                  return { text: '对方是补给运输员（supplier）：东西又贵又没什么稀罕的，按规矩不买；确实要买加 force:true。', failed: true };
                }
              }
              let clicked = await clickBuyOneButton();
              if (!clicked) { await act('/clientclick'); await sleep(2000); clicked = await clickBuyOneButton(); }
              if (!clicked) {
                const all = await buttons();
                const dis = all.find(b => ((b.text ?? '').includes('购买') || (b.text ?? '').includes('批发')) && (b.active === false || b.interactable === false));
                return { text: '没找到可用的单件收购按钮' + (dis ? '（界面上只有一个不可用的「' + (dis.text ?? '') + '」）' : '') + '，可能界面没开或客人已经走了；没有硬点。', failed: true };
              }
              const invBefore = await inventoryIds();
              const before = Number(((await get('/state')).store as { cash?: number } | undefined)?.cash ?? 0);
              await sleep(3500);
              const after = Number(((await get('/state')).store as { cash?: number } | undefined)?.cash ?? 0);
              const stored = await counterToStorage();
              const report = await boughtReport(invBefore);
              const bought = before - after > 0;
              return {
                text: (bought ? '买下 ' : '没买成 ') + target.id + '（' + target.name + '），花了 '
                  + (before - after) + '，余 ' + after + '，' + stored + ' 件收进主库存。' + report
                  + (after < 0 ? ' ⚠现金变负了！' : '')
                  + (bought && before - after > p1 * 1.5 ? ' ⚠实际花的比单件价多，可能买到多件。' : ''),
                ...(bought ? {} : { failed: true as const }),
              };
            }
            case 'ps_services': {
              await ensureOnline();
              const r = await get('/services');
              const list = (r.services as { id: string; name: string; cost: number; on: boolean; unlocked: boolean }[] | undefined) ?? [];
              const rows = list.map(x => (x.unlocked ? '[可用] ' : '[未解锁] ') + x.id + ' ' + x.name + ' 单价' + x.cost + ' 当日' + (x.on ? '已开' : '关闭'));
              return { text: rows.join(String.fromCharCode(10)) || '没有服务。' };
            }
            case 'ps_service': {
              await ensureOnline();
              const id = typeof args.id === 'string' ? args.id : '';
              if (!id) return { text: 'id 不能为空', failed: true };
              const on = args.on !== false;
              await act('/service?id=' + encodeURIComponent(id) + '&on=' + (on ? '1' : '0'));
              await sleep(2000);
              const r = await get('/services');
              const hit = ((r.services as { id: string; on: boolean; cost: number }[] | undefined) ?? []).find(x => x.id === id);
              if (!hit) return { text: '没有这个服务：' + id, failed: true };
              return { text: id + ' 现在 ' + (hit.on ? '已开启' : '已关闭') + '，单价 ' + hit.cost + '。' };
            }
            case 'ps_appraise': {
              await ensureOnline();
              const a = await get('/appraise');
              if (a.error) return { text: '谈判台上没有待鉴定的物品。先把货挪到柜台(ps_stock source=front 或 back)。', failed: true };
              return { text: JSON.stringify(a, null, 1) };
            }
            case 'ps_estimate': {
              await ensureOnline();
              const v = Number(args.value ?? 0);
              if (!Number.isFinite(v) || v <= 0) return { text: 'value 必须是正数', failed: true };
              await act(`/estimate?v=${Math.round(v)}`);
              await sleep(3000);
              return { text: '已报估价 ' + Math.round(v) + '。' + JSON.stringify(await get('/state')) };
            }
            case 'ps_shooting': {
              await ensureOnline();
              return { text: JSON.stringify(await get('/shooting')) };
            }
            case 'ps_shoot': {
              await ensureOnline();
              const c0 = await get('/client');
              const nm = String(c0.name ?? c0.id ?? '');
              return { text: await shootAug(nm) };
            }
            case 'ps_report': {
              await ensureOnline();
              const before = await get('/state');
              await act('/security');
              await sleep(3500);
              const after = await get('/state');
              const b = Number((before.store as { cash?: number } | undefined)?.cash ?? 0);
              const a = Number((after.store as { cash?: number } | undefined)?.cash ?? 0);
              return { text: '已按报警器，赏金变化 ' + (a - b) + '。' };
            }
            case 'ps_shutter': {
              await ensureOnline();
              const open = args.open !== false;
              await act('/shutter?mode=' + (open ? 'open' : 'close'));
              await sleep(2000);
              return { text: open ? '卷帘已开，开始营业。' : '卷帘已关，今天不再接客。' };
            }
            case 'ps_texts': {
              await ensureOnline();
              const rows = await screenTexts();
              let out = rows;
              try {
                const d = await get('/dialog');
                const extra = [d.text, d.clientText, d.playerText, d.secText]
                  .map(x => String(x ?? '').replace(/<[^>]*>/g, '').trim())
                  .filter(t => t.length > 0);
                for (const t of extra) if (!out.includes(t)) out = out.concat([t]);
              } catch { }
              return { text: out.length ? out.join(String.fromCharCode(10)) : '屏幕上没有文字。' };
            }
            case 'ps_phone': {
              await ensureOnline();
              await act('/phone');
              await sleep(2000);
              const rows = await screenTexts();
              return { text: '电话已打开。界面文字：' + String.fromCharCode(10) + rows.slice(0, 15).join(String.fromCharCode(10)) };
            }
            case 'ps_numbers': {
              await ensureOnline();
              const r = await get('/numbers');
              const n = (r.numbers as Record<string, number> | undefined) ?? {};
              return { text: Object.entries(n).map(([k, v]) => k + ' = ' + v).join(String.fromCharCode(10)) };
            }
            case 'ps_dial': {
              await ensureOnline();
              const number = String(args.number ?? '').replace(/[^0-9]/g, '');
              if (!number) return { text: 'number 必须是数字', failed: true };
              await act('/phone');
              await sleep(2000);
              for (const ch of number) {
                const ok = await clickExact(ch, 'PhoneElement');
                if (!ok) return { text: '电话键盘上没找到数字键 ' + ch + '，先 ps_phone 确认界面开了。', failed: true };
                await sleep(500);
              }
              for (let i = 0; i < 8; i++) {
                await sleep(1500);
                const rows = await screenTexts();
                const joined = rows.join(' ');
                if (joined.includes('结束通话') || joined.includes('抱歉') || joined.includes('呼叫')) continue;
                if (rows.length > 6) return { text: '已拨 ' + number + '。对方说：' + String.fromCharCode(10) + rows.slice(0, 12).join(String.fromCharCode(10)) };
              }
              const rows = await screenTexts();
              return { text: '已拨 ' + number + '，等待接通。当前界面：' + String.fromCharCode(10) + rows.slice(0, 12).join(String.fromCharCode(10)) };
            }
            case 'ps_tech': {
              await ensureOnline();
              const r = await get('/tech');
              const list = (r.upgrades as { id: string; title: string; cost: number; unlocked: boolean; prereq: boolean }[] | undefined) ?? [];
              const rows = list.map(u => (u.unlocked ? '[已有] ' : u.prereq ? '[可买] ' : '[前置未足] ')
                + u.id + ' ' + u.title + ' ' + u.cost);
              return { text: '现金 ' + String((r.cash as number | undefined) ?? '?') + '' + String.fromCharCode(10) + rows.join(String.fromCharCode(10)) };
            }
            case 'ps_buy_tech': {
              await ensureOnline();
              const id = typeof args.id === 'string' ? args.id : '';
              if (!id) return { text: 'id 不能为空', failed: true };
              const before = Number(((await get('/state')).store as { cash?: number } | undefined)?.cash ?? 0);
              await act('/buytech?id=' + encodeURIComponent(id));
              await sleep(2500);
              const r = await get('/tech');
              const hit = ((r.upgrades as { id: string; unlocked: boolean }[] | undefined) ?? []).find(u => u.id === id);
              const after = Number(((await get('/state')).store as { cash?: number } | undefined)?.cash ?? 0);
              if (!hit || hit.unlocked !== true) return { text: id + ' 没买成（可能前置未满足或钱不够），现金 ' + after + '。', failed: true };
              return { text: '买下 ' + id + '，花费 ' + (before - after) + '，余 ' + after + '。' };
            }
            case 'ps_calendar': {
              await ensureOnline();
              await act('/calendar');
              await sleep(2500);
              const rows = await screenTexts();
              return { text: rows.slice(0, 20).join(String.fromCharCode(10)) };
            }
            case 'ps_faucet': {
              await ensureOnline();
              if (args.toggle === true) { await act('/faucettoggle'); await sleep(1500); }
              const f = await get('/faucet');
              return { text: '水龙头：' + (f.gutterflow === true ? '沟渠水' : '铁锈水/原水') + '；可切换=' + String(f.canSwitch)
                + '，沟渠直供解锁=' + String(f.gutterUnlocked) + '，铁锈直供解锁=' + String(f.rustUnlocked)
                + (f.canSwitch === true ? '。切另一种用 ps_faucet {toggle:true}。' : '。') };
            }
            case 'ps_tankexpand': {
              await ensureOnline();
              const tk = String(args.tankK ?? 'inv'), tii = Number(args.tankI ?? 0);
              const mk = String(args.matK ?? 'inv'), mii = Number(args.matI ?? 0);
              let tankId = 'water_tank';
              try { const bt = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>; tankId = String((bt[tk] ?? [])[tii]?.id ?? 'water_tank'); } catch { }
              await act('/useon?sk=' + mk + '&si=' + mii + '&tk=' + tk + '&ti=' + tii);
              await sleep(2000);
              let ti2 = tii;
              try { const at = ((await get('/tags')).regions ?? {}) as Record<string, TagItem[]>; const found = (at[tk] ?? []).find(x => x.id === tankId); if (found) ti2 = Number(found.i ?? tii); } catch { }
              const r = await get('/waterreg?k=' + tk + '&i=' + ti2);
              return { text: '已用材料对储水罐走正常 useon 扩容流程（下标可能前移）：' + JSON.stringify(r).slice(0, 400) };
            }
            case 'ps_water': {
              await ensureOnline();
              const kk = String(args.k ?? 'back');
              const r = await get('/waterreg?k=' + kk + '&i=' + Number(args.i));
              if (r.error) return { text: String(r.error), failed: true };
              return { text: '纯度 ' + String(r.purity) + '，体积 ' + String(r.volume) + '/' + String(r.capacity) + ' ' + String.fromCharCode(10) + '成分：' + String(r.parts) };
            }
            case 'ps_tablet': {
              await ensureOnline();
              const kt = String(args.k ?? 'back');
              const ti = Number(args.i);
              let sk = '', si = -1;
              try {
                const tg = await get('/tags');
                const regs = ((tg.regions ?? {}) as Record<string, TagItem[]>);
                for (const reg of ['inv', 'back', 'showcase', 'front']) {
                  const arr = regs[reg] ?? [];
                  const hit = arr.find(x => String(x.id) === 'water_tablet');
                  if (hit) { sk = reg; si = Number(hit.i); break; }
                }
              } catch { }
              if (si < 0) return { text: '找不到净水药片（water_tablet）。请先买/拿一片放到 inv 或 back，再调用 ps_tablet。', failed: true };
              await act('/usetablet?sk=' + sk + '&si=' + si + '&tk=' + kt + '&ti=' + ti);
              await sleep(2500);
              const r = await get('/waterreg?k=' + kt + '&i=' + Number(args.i));
              return { text: '已消耗一片净水药片（来自 ' + sk + '[' + si + ']）：' + JSON.stringify(r).slice(0, 500) };
            }
            case 'ps_lamp': {
              await ensureOnline();
              const idx = Number(args.i);
              const want = String(args.target ?? 'foodThief');
              const sc = await get('/showcase');
              const list = (sc.items as { id: string; lamp?: string }[] | undefined) ?? [];
              const cur = list[idx];
              if (!cur) return { text: '橱窗里没有第 ' + idx + ' 件。现有：' + list.map((x, j) => j + '=' + x.id).join('、'), failed: true };
              if ((cur.lamp ?? '') === want) return { text: cur.id + ' 已经指向 ' + want + '。' };
              // 循环切换最多 3 次（一共只有三类目标）
              for (let n = 0; n < 3; n++) {
                await act('/lampreg?k=showcase&i=' + idx + '&t=1');
                await sleep(1200);
                const now = await get('/showcase');
                const after = ((now.items as { id: string; lamp?: string }[] | undefined) ?? [])[idx];
                if ((after?.lamp ?? '') === want) return { text: after?.id + ' 已指向 ' + want + '。' };
              }
              const fin = await get('/showcase');
              const end = ((fin.items as { id: string; lamp?: string }[] | undefined) ?? [])[idx];
              return { text: '没切到 ' + want + '，现在是 ' + String(end?.lamp), failed: true };
            }
            case 'ps_rep': {
              await ensureOnline();
              const r = await get('/rep');
              const list = (r.factions as { id: string; name: string; strength: number; influence: number }[] | undefined) ?? [];
              return { text: list.map(f => f.name + ' 力量' + f.strength + ' 影响' + f.influence).join(String.fromCharCode(10)) };
            }
            case 'ps_check': {
              await ensureOnline();
              const kind = String(args.kind ?? 'injector');
              const r = await get(kind === 'cigarette' ? '/cigarette' : '/inject');
              if (r.error) return { text: String(r.error), failed: true };
              const issues = (r.issues as string[] | undefined) ?? [];
              const verdict = issues.length === 0 ? '看标签没有异常，应为正品' : '有问题：' + issues.join('、');
              return { text: JSON.stringify(r) + String.fromCharCode(10) + verdict };
            }
            case 'ps_machines': {
              await ensureOnline();
              if (args.m === undefined) {
                const c = await get('/captures');
                const list = (c.doubledIndexed as { index: number; name: string }[] | undefined) ?? [];
                return { text: list.map(x => x.index + ' ' + x.name).join(String.fromCharCode(10)) };
              }
              const m = Number(args.m);
              const [slots, types] = await Promise.all([get('/machine?name=' + m), get('/slottypes?m=' + m)]);
              return { text: JSON.stringify({ slots, types }, null, 1) };
            }
            case 'ps_move': {
              await ensureOnline();
              const from = Number(args.from), fs = Number(args.fs), to = Number(args.to), ts = Number(args.ts);
              await act('/moveslot?from=' + from + '&fs=' + fs + '&to=' + to + '&ts=' + ts);
              await sleep(2000);
              return { text: '已搬：机器' + from + '槽' + fs + ' → 机器' + to + '槽' + ts };
            }
            case 'ps_blend': {
              await ensureOnline();
              const m = Number(args.m);
              const grid = Number(args.grid ?? 1), slot = Number(args.slot ?? 2);
              await act('/blend3?m=' + m + '&grid=' + grid + '&slot=' + slot);
              await sleep(3000);
              return { text: '搅拌机 ' + m + ' 已启动。用 ps_machines{m:' + m + '} 看槽里的产出。' };
            }
            case 'ps_pour': {
              await ensureOnline();
              const i = Number(args.i), m = Number(args.m), sv = Number(args.s);
              await act('/pour?ci=' + i + '&m=' + m + '&s=' + sv + '&c=0');
              await sleep(2500);
              return { text: '已把主库存第 ' + i + ' 件的液体倒进机器' + m + '槽' + sv + '。' };
            }
            case 'ps_boost': {
              await ensureOnline();
              const m = Number(args.m);
              await act('/boost?m=' + m);
              await sleep(4000);
              return { text: '已对机器 ' + m + ' 使用涡轮增压。' };
            }
            case 'ps_press': {
              await ensureOnline();
              const m = Number(args.m);
              const recipe = String(args.recipe ?? 'dream_dust');
              const cs = Number(args.cs ?? 1), og = Number(args.og ?? 2);
              await act('/recipe?m=' + m + '&id=' + encodeURIComponent(recipe));
              await sleep(2500);
              const clicked = await clickByText('输出');
              if (!clicked) return { text: '成型机界面没找到「输出」按钮。先用 ps_machines 确认机器序号。', failed: true };
              await sleep(3500);
              const slots = await get('/machine?name=' + m);
              return { text: '已按配方 ' + recipe + ' 输出。槽位：' + JSON.stringify(slots).slice(0, 500) };
            }
            case 'ps_recipes': {
              await ensureOnline();
              const r = await get('/recipes');
              const list = (r.recipes as string[] | undefined) ?? [];
              return { text: list.join('、') };
            }
            case 'ps_inspect': {
              await ensureOnline();
              const kk = String(args.k ?? 'back');
              const ii = Number(args.i);
              const r = await get('/tags');
              const it = ((r.regions ?? {}) as Record<string, TagItem[]>)[kk]?.[ii];
              if (!it) return { text: '找不到 ' + kk + ' 里的第 ' + ii + ' 件。', failed: true };
              if (it.inspectable !== true) return { text: it.id + ' ' + it.name + ' 不带「可检查」标签，没有真假问题。' };
              const magn = await magnifierPresent();
              if (!magn) return { text: it.id + ' ' + it.name + ' 是可检查物品（可能假货），但主库存没有放大镜，不能验，别买。', failed: true };
              const issues = it.issues ?? [];
              if (issues.length) return { text: it.id + ' ' + it.name + ' 验出问题：' + issues.join('、') + '。是假货，别买。' };
              return { text: it.id + ' ' + it.name + ' 验过了：没有异常，是正品。' };
            }
            case 'ps_dialog': {
              await ensureOnline();
              const d = await get('/dialog');
              const ch = (d.choices as { i: number; text: string; active?: boolean; enabled?: boolean }[] | undefined) ?? [];
              const dtxt = String(d.text ?? '').trim();
              const ctxtA = String(d.clientText ?? '').trim();
              const ptxtA = String(d.playerText ?? '').trim();
              const stxtA = String(d.secText ?? '').trim();
              if (d.active !== true && !ch.length && !dtxt) return { text: '现在没有进行中的对话。' };
              return { text: (d.source === 'phone' ? '电话对话' : '对话') + (d.active === true ? '进行中' : '不在进行') + (d.choiceMode ? '，等待选择' : '')
                + (ctxtA ? '\n客人说：' + ctxtA : '')
                + (ptxtA ? '\n我方：' + ptxtA : '')
                + (stxtA ? '\n旁白/保安：' + stxtA : '')
                + (dtxt && !ctxtA && !ptxtA && !stxtA ? '\n' + dtxt : '')
                + (ch.length ? '\n选项：' + ch.map(c => c.i + '=' + c.text + (c.enabled === false ? '（不可选）' : '')).join('；') + '（用 ps_choose）' : '\n没有选项（可用 ps_advance 或 ps_serve 继续）') };
            }
            case 'ps_advance': {
              await ensureOnline();
              await act('/advance');
              await sleep(900);
              const d = await get('/dialog');
              const ch = (d.choices as { i: number; text: string; active?: boolean; enabled?: boolean }[] | undefined) ?? [];
              const line = dialogLine(d);
              return { text: (d.active === true ? '已点继续，对话还在进行' : '对话已结束')
                + (line ? '\n' + line : '')
                + (ch.length ? '；选项：' + ch.map(c => c.i + '=' + c.text + (c.enabled === false ? '（不可选）' : '')).join('；') + '（用 ps_choose）' : '') };
            }
            case 'ps_choices': {
              await ensureOnline();
              const dd = await get('/dialog');
              const dch = (dd.choices as { i: number; text: string; active?: boolean; enabled?: boolean }[] | undefined) ?? [];
              if (dch.length) return { text: dch.map(c => c.i + '=' + c.text + (c.enabled === false ? '（不可选）' : '')).join(String.fromCharCode(10)) };
              const rows = await choiceRows();
              if (!rows.length) return { text: '现在没有对话选项。可能对方还没问话，或者界面已经关了。' };
              return { text: rows.map((b, n) => n + ': ' + b.text + '  (i=' + b.index + ')').join(String.fromCharCode(10)) };
            }
            case 'ps_choose': {
              await ensureOnline();
              {
                const dd = await get('/dialog');
                const dch = (dd.choices as { i: number; text: string; active?: boolean; enabled?: boolean }[] | undefined) ?? [];
                if (dch.length) {
                  let hit: { i: number; text: string; enabled?: boolean } | undefined;
                  if (typeof args.text === 'string' && args.text.trim()) {
                    const want = args.text.trim();
                    hit = dch.find(b => b.text.includes(want)) ?? dch.find(b => want.includes(b.text) && b.text.length > 0);
                  } else {
                    const i = Number(args.i ?? NaN);
                    if (Number.isFinite(i)) hit = dch.find(b => b.i === i);
                  }
                  if (!hit) return { text: '没找到这个对话选项。现在是：' + dch.map(b => b.i + '=' + b.text).join('、'), failed: true };
                  if (hit.enabled === false) return { text: '「' + hit.text + '」现在不可选（灰的），换一个或先 ps_advance。', failed: true };
                  await act('/dlgchoice?i=' + hit.i);
                  await sleep(1500);
                  const rows = await screenTexts();
                  let dlgAfter = '';
                  try { const d2 = await get('/dialog'); dlgAfter = dialogLine(d2); } catch { }
                  return { text: '选了「' + hit.text + '」。' + (dlgAfter ? String.fromCharCode(10) + dlgAfter : '') + String.fromCharCode(10) + (rows.length ? rows.slice(0, 8).join(String.fromCharCode(10)) + String.fromCharCode(10) : '') + '接着 ps_serve 或 ps_advance 继续。' };
                }
              }
              const rows = await choiceRows();
              if (!rows.length) return { text: '现在没有可选的对话选项。', failed: true };
              let hit: { index: number; text: string } | undefined;
              if (typeof args.text === 'string' && args.text.trim()) {
                const want = args.text.trim();
                hit = rows.find(b => b.text.includes(want)) ?? rows.find(b => want.includes(b.text) && b.text.length > 0);
              } else {
                const i = Number(args.i ?? NaN);
                if (Number.isFinite(i)) hit = rows.find(b => b.index === i);
              }
              if (!hit) {
                return { text: '没找到这个选项。现在是：' + rows.map((b, n) => n + '=' + b.text).join('、'), failed: true };
              }
              await act('/uiclick?i=' + hit.index);
              await sleep(2500);
              const said = await screenTexts();
              const next = await choiceRows();
              return {
                text: '选了「' + hit.text + '」。' + String.fromCharCode(10)
                  + (said.length ? said.slice(0, 12).join(String.fromCharCode(10)) : '')
                  + (next.length ? String.fromCharCode(10) + '新选项：' + next.map((b, n) => n + '=' + b.text).join('、') : ''),
              };
            }
            case 'ps_containers': {
              await ensureOnline();
              const r = await get('/containers');
              const list = (r.containers as { c: number; owner: string; ownerId?: string; items: { i: number; id: string; name: string; contraband?: boolean; stolen?: boolean }[] }[] | undefined) ?? [];
              const out: string[] = [];
              for (const box of list) {
                out.push('容器[' + box.c + '] ' + box.owner + (box.ownerId ? ' (' + box.ownerId + ')' : '') + (box.items.length ? '' : '：空'));
                for (const it of box.items) {
                  out.push('    #' + it.i + ' ' + it.id + ' ' + it.name + (it.contraband ? ' [违禁]' : '') + (it.stolen ? ' [赃物]' : ''));
                }
              }
              return { text: out.length ? out.join(String.fromCharCode(10)) : '没有可打开的容器。' };
            }
            case 'ps_takeout': {
              await ensureOnline();
              const c = Number(args.c), i = Number(args.i);
              const to = typeof args.to === 'string' ? args.to : 'inv';
              const beforeC = await get('/containers');
              const box = ((beforeC.containers as { c: number; owner: string; items: { i: number; id: string; name: string }[] }[] | undefined) ?? []).find(x => x.c === c);
              const target = box?.items.find(x => x.i === i);
              const label = target ? target.id + ' ' + target.name : ('#' + i);
              await act('/takeout?c=' + c + '&i=' + i + '&to=' + encodeURIComponent(to));
              await sleep(2500);
              const afterC = await get('/containers');
              const box2 = ((afterC.containers as { c: number; items: unknown[] }[] | undefined) ?? []).find(x => x.c === c);
              return { text: '已把 ' + label + ' 从容器[' + c + '] 取到 ' + to + '。该容器现在还剩 ' + (box2 ? box2.items.length : '?') + ' 件。' };
            }
            case 'ps_day_end': {
              await ensureOnline();
              const dayOf = async (): Promise<number | null> => {
                const rows = await screenTexts();
                for (const t of rows) {
                  const m = t.match(/第\s*(\d+)\s*天/);
                  if (m) return Number(m[1]);
                }
                return null;
              };
              const day0 = await dayOf();
              const sd0 = Number((((await get('/state')).store as { day?: number } | undefined)?.day) ?? -1);
              const guard = await get('/guard');
              if (guard.shutterClosed !== true) {
                await act('/shutter?mode=close');
                await sleep(2500);
              }
              // 只按一次床。「是」和「结束营业」由模组 AutoConfirm 负责点，
              // 这里绝不能补点，否则一天会被结束两次、直接跳到后天。
              await act('/sleep');
              let crossed = false;
              for (let i = 0; i < 12; i++) {
                await sleep(2500);
                const d = await dayOf();
                if (d !== null && day0 !== null && d !== day0) { crossed = true; break; }
                const sd = Number((((await get('/state')).store as { day?: number } | undefined)?.day) ?? -1);
                if (sd !== sd0) { crossed = true; break; }
              }
              if (!crossed) {
                const now = await get('/state');
                const g = await get('/guard');
                return {
                  text: '按了床但没看到天数变化（可能还在结算，或今天已经睡过了）。没有补点，避免一天跳两天。'
                    + ' guard=' + JSON.stringify(g) + ' state=' + JSON.stringify(now),
                };
              }
              // 入睡后的弹窗：夜间服务报告 / 打烊结算面板。读完关掉，不挡屏幕。
              await sleep(1500);
              await act('/closeeod');
              await sleep(800);
              let calOpen = true;
              for (let i = 0; i < 8; i++) {
                await act('/close');
                await sleep(900);
                const g2 = await get('/guard');
                calOpen = g2.calendarOpen === true;
                if (!calOpen) break;
                await sleep(800);
              }
              const dNow = await dayOf();
              return { text: '已进入下一天（第 ' + String(day0 ?? '?') + ' 天 → 第 ' + String(dNow ?? '?') + ' 天）。'
                + (calOpen ? '日历/夜间报告面板还开着，没关掉（再试一次 /close 或手动关）。' : '夜间报告已关。') };
            }
            case 'ps_go_out': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'go';
              if (action === 'return') {
                await act('/returnnow');
                await sleep(4000);
                return { text: JSON.stringify(await get('/mapinfo'), null, 1) };
              }
              if (action === 'scavenge') {
                const times = Number(args.times ?? 0);
                const n = times > 0 ? Math.min(10, times) : 5;
                for (let i = 0; i < n; i++) {
                  await act('/scavenge');
                  await sleep(3500);
                }
                return { text: '已拾荒 ' + n + ' 次。记得 action=return 回店，留在垃圾场的东西会消失。' };
              }
              const id = typeof args.id === 'string' ? args.id : 'dumping_ground';
              const guard = await get('/guard');
              if (guard.shutterClosed !== true) {
                await act('/shutter?mode=close');
                await sleep(2500);
              }
              await act('/outside');
              await sleep(2500);
              await act('/travel?id=' + encodeURIComponent(id));
              await sleep(6000);
              return { text: JSON.stringify(await get('/mapinfo'), null, 1) };
            }
            case 'ps_item': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'read';
              if (action === 'find') {
                const q = typeof args.q === 'string' ? args.q.trim() : '';
                if (!q) return { text: 'q 不能为空', failed: true };
                await act('/find?q=' + enc(q));
                await sleep(900);
                const c = await get('/captures');
                const list = (c.doubledIndexed as { index: number; name: string }[] | undefined) ?? [];
                return { text: '已登记 ' + q + '。最近捕获：' + String.fromCharCode(10) + list.slice(-8).map(x => x.index + ' ' + x.name).join(String.fromCharCode(10)) };
              }
              if (action === 'children') {
                const m = Number(args.m);
                if (!Number.isFinite(m)) return { text: 'children 需要 m', failed: true };
                return { text: JSON.stringify(await get('/childinv?m=' + m), null, 1) };
              }
              if (action === 'dmtake') {
                const i = Number(args.i);
                if (!Number.isFinite(i)) return { text: 'dmtake 需要 i', failed: true };
                await act('/dmtake?i=' + i + '&to=' + enc(String(args.to ?? 'inv')));
                await sleep(1000);
                return { text: '已请求把捕获物品 ' + i + ' 取到 ' + String(args.to ?? 'inv') + '。' };
              }
              if (action === 'moveout') {
                const m = Number(args.m), s = Number(args.s ?? 0), c = Number(args.c);
                if (!Number.isFinite(m) || !Number.isFinite(c)) return { text: 'moveout 需要 m、s、c', failed: true };
                await act('/moveout?m=' + m + '&s=' + s + '&c=' + c);
                await sleep(1000);
                return { text: '已请求把机器 ' + m + ' 槽 ' + s + ' 搬到容器 ' + c + '。' };
              }
              if (action === 'sub') {
                const m = Number(args.m), child = Number(args.child);
                if (!Number.isFinite(m) || !Number.isFinite(child)) return { text: '需要 m 和 child', failed: true };
                return { text: JSON.stringify(await get('/invitems?m=' + m + '&c=' + child), null, 1) };
              }
              if (action === 'putin') {
                const c = Number(args.c), i = Number(args.i);
                if (!Number.isFinite(c) || !Number.isFinite(i)) return { text: '需要 c 和 i', failed: true };
                await act('/putin?k=' + enc(String(args.k ?? 'inv')) + '&i=' + i + '&c=' + c);
                await sleep(1200);
                const r = await get('/containers');
                const box = ((r.containers as { c: number; items: unknown[] }[] | undefined) ?? []).find(x => x.c === c);
                return { text: '已放入容器[' + c + ']。该容器现在 ' + (box ? box.items.length : '?') + ' 件。' };
              }
              if (action === 'put' || action === 'take') {
                const m = Number(args.m), child = Number(args.child), i = Number(args.i);
                if (!Number.isFinite(m) || !Number.isFinite(child) || !Number.isFinite(i)) return { text: '需要 m、child 和 i', failed: true };
                const to = String(args.to ?? 'inv');
                if (action === 'put') await act('/invput?m=' + m + '&c=' + child + '&k=' + enc(String(args.k ?? 'inv')) + '&i=' + i);
                else await act('/invtake?m=' + m + '&c=' + child + '&i=' + i + '&to=' + enc(to));
                await sleep(1200);
                const after = await get('/invitems?m=' + m + '&c=' + child);
                return { text: (action === 'put' ? '已放入子库存。' : '已从子库存取出。') + ' 子库存现在：' + JSON.stringify(after).slice(0, 1800) };
              }
              if (args.m !== undefined) {
                const m = Number(args.m), s = args.s === undefined ? undefined : Number(args.s);
                if (!Number.isFinite(m)) return { text: 'm 无效', failed: true };
                return { text: JSON.stringify(await get('/item?m=' + m + (s === undefined ? '' : '&s=' + s)), null, 1) };
              }
              const i = Number(args.i);
              if (!Number.isFinite(i)) return { text: '需要 m（捕获物品）或 k+i（区域物品）', failed: true };
              return { text: JSON.stringify(await get('/itemat?k=' + enc(String(args.k ?? 'inv')) + '&i=' + i), null, 1) };
            }
            case 'ps_machine': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'read';
              if (action === 'find') {
                const q = typeof args.q === 'string' ? args.q.trim() : '';
                if (!q) return { text: 'q 不能为空', failed: true };
                await act('/find?q=' + enc(q));
                await sleep(900);
                const c = await get('/captures');
                const list = (c.doubledIndexed as { index: number; name: string }[] | undefined) ?? [];
                return { text: '已登记 ' + q + '。最近捕获：' + String.fromCharCode(10) + list.slice(-8).map(x => x.index + ' ' + x.name).join(String.fromCharCode(10)) };
              }
              if (action === 'close') {
                await act('/closeall');
                await sleep(500);
                return { text: '已请求关闭窗口。' };
              }
              if (action === 'buttons') {
                const [mb, ui] = await Promise.all([get('/mbuttons'), get('/ui')]);
                return { text: JSON.stringify({ machineButtons: mb.buttons ?? [], uiButtons: ui.buttons ?? [] }, null, 1) };
              }
              if (action === 'press') {
                if (args.text !== undefined) await act('/mpresstext?t=' + enc(args.text));
                else if (args.button !== undefined) await act('/mpress?i=' + Number(args.button));
                else return { text: 'press 需要 text 或 button', failed: true };
                await sleep(700);
                return { text: '已按机器按钮。' };
              }
              if (action === 'uiclick') {
                if (args.button !== undefined) await act('/uiclick?i=' + Number(args.button));
                else if (args.text !== undefined) {
                  const ui = await get('/ui');
                  const list = (ui.buttons as UiButton[] | undefined) ?? [];
                  const hit = list.find(b => (b.text ?? '').trim() === String(args.text) && b.active !== false && b.interactable !== false);
                  if (!hit) return { text: '没找到文字完全匹配的界面按钮：' + String(args.text), failed: true };
                  await act('/uiclick?i=' + hit.index);
                }
                else return { text: 'uiclick 需要 text 或 button', failed: true };
                await sleep(700);
                return { text: '已点界面按钮。' };
              }
              const m = Number(args.m);
              if (!Number.isFinite(m)) return { text: '这个动作需要 m', failed: true };
              if (action === 'read') {
                const [slots, types] = await Promise.all([get('/machine?name=' + m), get('/slottypes?m=' + m)]);
                return { text: JSON.stringify({ slots, types }, null, 1) };
              }
              if (action === 'open') {
                await act('/opencontent?m=' + m);
                await sleep(900);
                return { text: '已请求打开捕获物品 ' + m + '。用 action=buttons 看界面。' };
              }
              if (action === 'put') {
                const s = Number(args.s), i = Number(args.i);
                if (!Number.isFinite(s) || !Number.isFinite(i)) return { text: 'put 需要 m、s、i', failed: true };
                await act('/slotput?k=' + enc(String(args.k ?? 'inv')) + '&i=' + i + '&m=' + m + '&s=' + s);
                await sleep(1000);
                return { text: '已请求放入机器 ' + m + ' 槽 ' + s + '：' + JSON.stringify(await get('/machine?name=' + m)).slice(0, 1600) };
              }
              if (action === 'take') {
                const s = Number(args.s);
                if (!Number.isFinite(s)) return { text: 'take 需要 m 和 s', failed: true };
                await act('/slottake?m=' + m + '&s=' + s + '&to=' + enc(String(args.to ?? 'inv')));
                await sleep(1000);
                return { text: '已请求取出机器 ' + m + ' 槽 ' + s + '：' + JSON.stringify(await get('/machine?name=' + m)).slice(0, 1600) };
              }
              if (action === 'toggle') {
                if (args.s !== undefined) await act('/toggle?m=' + m + '&s=' + Number(args.s));
                else if (args.k !== undefined) await act('/toggle?k=' + enc(args.k) + '&i=' + Number(args.i ?? 0));
                else await act('/toggle?m=' + m);
                await sleep(900);
                return { text: '已请求切换。' };
              }
              return { text: '未知 action：' + action, failed: true };
            }
            case 'ps_use': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'on';
              const sk = String(args.sk ?? 'inv'), tk = String(args.tk ?? 'inv');
              const si = Number(args.si ?? 0), ti = Number(args.ti ?? 0), tm = Number(args.tm ?? -1), ts = Number(args.ts ?? 0);
              const checkFlag = (args.check === true || args.check === 1 || args.check === '1') ? '1' : '0';
              if (action === 'on' || action === 'check') {
                await act('/useon?sk=' + enc(sk) + '&si=' + si + '&tk=' + enc(tk) + '&ti=' + ti + '&tm=' + tm + '&ts=' + ts + (action === 'check' ? '&check=1' : ''));
                await sleep(1200);
                let target: Json = {};
                if (tm >= 0) target = await get('/item?m=' + tm + '&s=' + ts);
                else if (tk === 'dm') target = await get('/item?m=' + ti);
                else target = await get('/itemat?k=' + enc(tk) + '&i=' + ti);
                return { text: (action === 'check' ? '已检查（不执行）。' : '已请求使用。') + JSON.stringify(target).slice(0, 1200) };
              }
              if (action === 'activate') {
                const k = String(args.k ?? sk), i = Number(args.i ?? si);
                await act('/activate?k=' + enc(k) + '&i=' + i);
                await sleep(1000);
                return { text: '已请求激活：' + JSON.stringify(await get('/itemat?k=' + enc(k) + '&i=' + i)).slice(0, 1000) };
              }
              if (action === 'toggle') {
                if (args.m !== undefined) await act('/toggle?m=' + Number(args.m) + (args.s === undefined ? '' : '&s=' + Number(args.s)));
                else await act('/toggle?k=' + enc(String(args.k ?? 'inv')) + '&i=' + Number(args.i ?? 0));
                await sleep(900);
                return { text: '已请求切换。' };
              }
              if (action === 'faucet') {
                const k = String(args.k ?? 'inv'), i = Number(args.i ?? 0);
                await act('/faucetuse?k=' + enc(k) + '&i=' + i + '&check=' + checkFlag);
                await sleep(1000);
                return { text: '已请求接水龙头：' + JSON.stringify(await get('/waterreg?k=' + enc(k) + '&i=' + i)).slice(0, 1000) };
              }
              if (action === 'filterinstall') {
                const m = Number(args.m), i = Number(args.i ?? 0);
                if (!Number.isFinite(m)) return { text: 'filterinstall 需要 m', failed: true };
                await act('/filterinstall?m=' + m + '&k=' + enc(String(args.k ?? 'inv')) + '&i=' + i);
                await sleep(1000);
                return { text: '已请求给容器 ' + m + ' 安装滤材。' };
              }
              if (action === 'filterremove') {
                const m = Number(args.m);
                if (!Number.isFinite(m)) return { text: 'filterremove 需要 m', failed: true };
                await act('/filterremove?m=' + m + '&to=' + enc(String(args.to ?? 'inv')));
                await sleep(1000);
                return { text: '已请求从容器 ' + m + ' 取出滤材。' };
              }
              if (action === 'useitem') {
                await act('/useitem?k=' + enc(String(args.k ?? 'inv')) + '&i=' + Number(args.i ?? 0));
                await sleep(1000);
                return { text: '已请求单击使用物品。' };
              }
              if (action === 'subuse') {
                const m = Number(args.m), child = Number(args.child), i = Number(args.i ?? 0);
                if (!Number.isFinite(m) || !Number.isFinite(child)) return { text: 'subuse 需要 m 和 child', failed: true };
                await act('/invuseon?sk=' + enc(sk) + '&si=' + si + '&m=' + m + '&c=' + child + '&i=' + i + '&check=' + checkFlag);
                await sleep(1200);
                return { text: '已请求对子库存物品使用。子库存：' + JSON.stringify(await get('/invitems?m=' + m + '&c=' + child)).slice(0, 1500) };
              }
              if (action === 'cageuse' || action === 'rasuse') {
                const m = Number(args.m), i = Number(args.i ?? 0);
                if (!Number.isFinite(m)) return { text: action + ' 需要 m', failed: true };
                await act((action === 'cageuse' ? '/cageuseon?sk=' : '/rasuseon?sk=') + enc(sk) + '&si=' + si + '&m=' + m + '&i=' + i + '&check=' + checkFlag);
                await sleep(1200);
                const r = await get((action === 'cageuse' ? '/cage?m=' : '/ras?m=') + m);
                return { text: '已请求对宿主内物品使用。' + JSON.stringify(r).slice(0, 1500) };
              }
              if (action === 'liq') {
                await act('/liq?sk=' + enc(sk) + '&si=' + si + '&tk=' + enc(tk) + '&ti=' + ti + '&tm=' + tm + '&ts=' + ts);
                await sleep(1200);
                let target: Json = {};
                if (tm >= 0) target = await get('/item?m=' + tm + '&s=' + ts);
                else if (tk === 'dm') target = await get('/item?m=' + ti);
                else target = await get('/waterreg?k=' + enc(tk) + '&i=' + ti);
                return { text: '已请求倒液。' + JSON.stringify(target).slice(0, 1500) };
              }
              if (action === 'dump') {
                const k = String(args.k ?? sk), i = Number(args.i ?? si);
                await act('/dump?k=' + enc(k) + '&i=' + i);
                await sleep(1000);
                return { text: '已请求倒空 ' + k + '[' + i + ']。' };
              }
              if (action === 'empty') {
                const m = Number(args.m), s = Number(args.s ?? 0);
                if (!Number.isFinite(m)) return { text: 'empty 需要 m 和 s', failed: true };
                await act('/empty?m=' + m + '&s=' + s);
                await sleep(1000);
                return { text: '已请求倒空机器 ' + m + ' 槽 ' + s + ' 的容器。' };
              }
              return { text: '未知 action：' + action, failed: true };
            }
            case 'ps_brew': {
              await ensureOnline();
              const m = Number(args.m);
              if (!Number.isFinite(m)) return { text: '需要 m（酒瓶或催陈器捕获序号）', failed: true };
              const action = typeof args.action === 'string' ? args.action : 'state';
              if (action === 'state') return { text: JSON.stringify(await get('/brewstate?m=' + m), null, 1) };
              if (action === 'start') {
                await act('/brewstart?m=' + m + '&force=' + ((args.force === true || args.force === 1) ? '1' : '0'));
                await sleep(1500);
                return { text: JSON.stringify(await get('/brewstate?m=' + m), null, 1) };
              }
              if (action === 'cycle') {
                const days = Math.min(30, Math.max(1, Number(args.days ?? 1) || 1));
                await act('/brewcycle?m=' + m + '&days=' + days);
                await sleep(Math.min(12000, 1500 + days * 300));
                return { text: JSON.stringify(await get('/brewstate?m=' + m), null, 1) };
              }
              return { text: '未知 action：' + action, failed: true };
            }
            case 'ps_farm': {
              await ensureOnline();
              const kind = String(args.kind ?? '');
              const action = typeof args.action === 'string' ? args.action : 'read';
              const m = Number(args.m);
              if (!['cage', 'ras', 'feed', 'butcher'].includes(kind)) return { text: 'kind 只能是 cage / ras / feed / butcher', failed: true };
              if (action === 'read') {
                if (!Number.isFinite(m)) return { text: 'read 需要 m', failed: true };
                return { text: JSON.stringify(await get('/' + kind + '?m=' + m), null, 1) };
              }
              if (!Number.isFinite(m)) return { text: '这个动作需要 m', failed: true };
              const k = String(args.k ?? 'inv'), i = Number(args.i ?? 0), to = String(args.to ?? 'inv');
              const checkFlag = (args.check === true || args.check === 1 || args.check === '1') ? '1' : '0';
              let path = '';
              if (kind === 'cage' || kind === 'ras') {
                const base = '/' + kind;
                if (action === 'slotput') path = base + 'slotput?m=' + m + '&s=' + enc(String(args.s ?? (kind === 'cage' ? 'dispenser' : 'water'))) + '&k=' + enc(k) + '&i=' + i;
                else if (action === 'slotget') path = base + 'slotget?m=' + m + '&s=' + enc(String(args.s ?? (kind === 'cage' ? 'dispenser' : 'water'))) + '&to=' + enc(to);
                else if (action === 'use') path = base + 'useon?sk=' + enc(String(args.sk ?? 'inv')) + '&si=' + Number(args.si ?? 0) + '&m=' + m + '&i=' + i + '&check=' + checkFlag;
                else if (action === 'filterput' && kind === 'ras') path = '/rasfilter?m=' + m + '&k=' + enc(k) + '&i=' + i + '&s=' + String(args.s ?? -1);
                else if (action === 'filterget' && kind === 'ras') path = '/rasfilterget?m=' + m + '&s=' + String(args.s ?? 0) + '&to=' + enc(to);
                else return { text: kind + ' 不支持 action=' + action, failed: true };
              } else if (kind === 'feed') {
                if (action === 'feedput') path = '/feedput?m=' + m + '&k=' + enc(k) + '&i=' + i;
                else if (action === 'feedtake') path = '/feedtake?m=' + m + '&i=' + i + '&to=' + enc(to);
                else if (action === 'blend') path = '/feedblend?m=' + m;
                else if (action === 'empty') path = '/feedempty?m=' + m;
                else if (action === 'target') path = '/feedtarget?m=' + m + '&percent=' + Number(args.percent ?? 85);
                else if (action === 'auto') {
                  const on = args.on === undefined ? '1' : ((args.on === true || args.on === 1 || args.on === '1') ? '1' : '0');
                  path = '/feedauto?m=' + m + '&on=' + on;
                }
                else return { text: 'feed 不支持 action=' + action, failed: true };
              } else {
                if (action === 'set') {
                  const key = String(args.key ?? ''), value = String(args.value ?? '');
                  if (!key) return { text: 'butcher set 需要 key', failed: true };
                  path = '/butcherset?m=' + m + '&k=' + enc(key) + '&v=' + enc(value) + '&page=' + enc(String(args.page ?? 'cage'));
                }
                else if (action === 'run') path = '/butcherrun?m=' + m;
                else if (action === 'content') path = '/butchercontent?m=' + m;
                else if (action === 'copy') path = '/butchercopy?m=' + m;
                else if (action === 'paste') path = '/butcherpaste?m=' + m;
                else if (action === 'take') path = '/butchertake?m=' + m + '&i=' + i + '&to=' + enc(to);
                else return { text: 'butcher 不支持 action=' + action, failed: true };
              }
              await act(path);
              await sleep(1200);
              return { text: '已请求 ' + kind + ' ' + action + '。当前：' + JSON.stringify(await get('/' + kind + '?m=' + m)).slice(0, 2800) };
            }
            case 'ps_device': {
              await ensureOnline();
              const kind = String(args.kind ?? '');
              const action = typeof args.action === 'string' ? args.action : 'read';
              const m = Number(args.m);
              if (!Number.isFinite(m)) return { text: '需要 m（捕获序号）', failed: true };
              if (kind === 'reactor') {
                if (action === 'spend') {
                  const node = String(args.node ?? '');
                  if (!node) return { text: 'spend 需要 node', failed: true };
                  await act('/reactorspend?m=' + m + '&node=' + enc(node));
                  await sleep(1200);
                }
                else if (action !== 'read') return { text: 'reactor 不支持 action=' + action, failed: true };
                return { text: JSON.stringify(await get('/reactor?m=' + m), null, 1) };
              }
              if (kind === 'cassette') {
                if (['play', 'stop', 'prev', 'next'].includes(action)) {
                  await act('/cassette?act=' + action);
                  await sleep(900);
                }
                else if (action !== 'read') return { text: 'cassette 的 action 只能是 play / stop / prev / next', failed: true };
                return { text: JSON.stringify(await get('/machine?name=' + m), null, 1) };
              }
              if (kind === 'vending') {
                if (action === 'cash') {
                  await act('/vendcash?m=' + m);
                  await sleep(1500);
                }
                else if (action === 'apply') {
                  const s = Number(args.s), i = Number(args.i);
                  if (!Number.isFinite(s) || !Number.isFinite(i)) return { text: 'apply 需要 m、s、i', failed: true };
                  await act('/applyvending?m=' + m + '&s=' + s + '&k=' + enc(String(args.k ?? 'inv')) + '&i=' + i);
                  await sleep(1500);
                }
                else if (action !== 'read') return { text: 'vending 的 action 只能是 read / cash / apply', failed: true };
                return { text: JSON.stringify(await get('/machine?name=' + m), null, 1) };
              }
              if (kind === 'hopper') {
                if (action === 'set') {
                  const qs: string[] = ['m=' + m];
                  for (const key of ['order', 'keep', 'mode', 'filter', 'color', 'onAdd', 'onMove']) {
                    if (args[key] !== undefined) qs.push(key + '=' + enc(args[key]));
                  }
                  await act('/hopperset?' + qs.join('&'));
                  await sleep(1200);
                }
                else if (action === 'unlink') {
                  await act('/hopperunlink?m=' + m);
                  await sleep(1200);
                }
                else if (action !== 'read') return { text: 'hopper 的 action 只能是 read / set / unlink', failed: true };
                return { text: JSON.stringify(await get('/hopperinfo?m=' + m), null, 1) };
              }
              if (kind === 'printer') {
                if (action === 'upgrade') {
                  const i = Number(args.i);
                  if (!Number.isFinite(i)) return { text: 'upgrade 需要 k 和 i', failed: true };
                  await act('/printerupgrade?m=' + m + '&k=' + enc(String(args.k ?? 'inv')) + '&i=' + i);
                  await sleep(1200);
                }
                else if (action !== 'read') return { text: 'printer 的 action 只能是 read / upgrade', failed: true };
                return { text: JSON.stringify(await get('/printerinfo?m=' + m), null, 1) };
              }
              return { text: 'kind 只能是 reactor / cassette / vending / hopper / printer', failed: true };
            }
            case 'ps_place': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'pos';
              const k = String(args.k ?? 'inv'), i = Number(args.i);
              if (!Number.isFinite(i)) return { text: '需要 i', failed: true };
              if (action === 'pos') return { text: JSON.stringify(await get('/itempos?k=' + enc(k) + '&i=' + i), null, 1) };
              if (action === 'at') {
                const x = Number(args.x), y = Number(args.y);
                if (!Number.isFinite(x) || !Number.isFinite(y)) return { text: 'at 需要 x 和 y', failed: true };
                await act('/placeat?k=' + enc(k) + '&i=' + i + '&t=' + enc(String(args.t ?? 'inv')) + '&x=' + x + '&y=' + y);
                await sleep(900);
              }
              else if (action === 'adj') {
                const ti = Number(args.ti);
                if (!Number.isFinite(ti)) return { text: 'adj 需要 tk 和 ti', failed: true };
                await act('/placeadj?k=' + enc(k) + '&i=' + i + '&tk=' + enc(String(args.tk ?? 'inv')) + '&ti=' + ti + '&side=' + enc(String(args.side ?? 'any')));
                await sleep(900);
              }
              else return { text: '未知 action：' + action, failed: true };
              return { text: '已请求摆放。现在位置：' + JSON.stringify(await get('/itempos?k=' + enc(k) + '&i=' + i)) };
            }
            case 'ps_preset': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'list';
              let m = args.m !== undefined ? Number(args.m) : NaN;
              if (!Number.isFinite(m)) {
                await act('/find?q=storage_coordinator');
                await sleep(900);
                const c = await get('/captures');
                const list = (c.doubledIndexed as { index: number; name: string }[] | undefined) ?? [];
                const hit = [...list].reverse().find(x => /仓储|storage/i.test(x.name)) ?? list[list.length - 1];
                if (!hit) return { text: '找不到仓储管理器（storage_coordinator）', failed: true };
                m = Number(hit.index);
              }
              const read = async (): Promise<string> => JSON.stringify(await get('/presets?m=' + m), null, 1);
              if (action === 'list') return { text: await read() };
              if (action === 'open') {
                await act('/openmachine?i=' + m);
                await sleep(900);
                return { text: '已请求打开仓储管理器窗口。' + await read() };
              }
              if (action === 'new') {
                await act('/presetnew?m=' + m + '&name=' + enc(args.name ?? '') + '&key=' + enc(args.key ?? '0'));
                await sleep(900);
                return { text: await read() };
              }
              if (action === 'rename') {
                if (args.preset === undefined || args.name === undefined) return { text: 'rename 需要 preset 和 name', failed: true };
                await act('/presetrename?m=' + m + '&preset=' + Number(args.preset) + '&name=' + enc(args.name));
                await sleep(900);
                return { text: await read() };
              }
              if (action === 'delete') {
                if (args.preset === undefined) return { text: 'delete 需要 preset', failed: true };
                await act('/presetdelete?m=' + m + '&preset=' + Number(args.preset));
                await sleep(900);
                return { text: await read() };
              }
              if (action === 'add') {
                if (args.preset === undefined) return { text: 'add 需要 preset', failed: true };
                let qs = '/presetadd?m=' + m + '&preset=' + Number(args.preset);
                if (args.item !== undefined) qs += '&item=' + Number(args.item);
                else if (args.k !== undefined && args.i !== undefined) qs += '&k=' + enc(args.k) + '&i=' + Number(args.i);
                else return { text: 'add 需要 item（捕获序号）或 k+i', failed: true };
                await act(qs);
                await sleep(900);
                return { text: await read() };
              }
              if (action === 'remove') {
                if (args.preset === undefined || args.idx === undefined) return { text: 'remove 需要 preset 和 idx', failed: true };
                await act('/presetremove?m=' + m + '&preset=' + Number(args.preset) + '&idx=' + Number(args.idx));
                await sleep(900);
                return { text: await read() };
              }
              if (action === 'bind') {
                if (args.preset === undefined || args.key === undefined) return { text: 'bind 需要 preset 和 key', failed: true };
                await act('/presetbind?m=' + m + '&preset=' + Number(args.preset) + '&key=' + enc(args.key));
                await sleep(900);
                return { text: await read() };
              }
              if (action === 'toggle') {
                if (args.preset === undefined) return { text: 'toggle 需要 preset', failed: true };
                await act('/presettoggle?m=' + m + '&preset=' + Number(args.preset));
                await sleep(900);
                return { text: '已请求打开/关闭预设 ' + String(args.preset) + '。' + await read() };
              }
              return { text: '未知 action：' + action, failed: true };
            }
            case 'ps_waterlab': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'test';
              const k = String(args.k ?? 'inv'), i = Number(args.i);
              if (!Number.isFinite(i)) return { text: '需要 i', failed: true };
              if (action === 'scan') {
                const m = Number(args.m);
                if (!Number.isFinite(m)) return { text: 'scan 需要 m（扫描仪捕获序号）', failed: true };
                await act('/waterscan?k=' + enc(k) + '&i=' + i + '&m=' + m);
                await sleep(1200);
                const water = await get('/waterreg?k=' + enc(k) + '&i=' + i);
                return { text: '已请求用扫描仪检测（窗口会打开）。' + JSON.stringify(water).slice(0, 1800) };
              }
              if (action !== 'test') return { text: '未知 action：' + action, failed: true };
              await act('/find?q=water_test_strip');
              await sleep(800);
              await act('/watertest?k=' + enc(k) + '&i=' + i);
              await sleep(1200);
              const water = await get('/waterreg?k=' + enc(k) + '&i=' + i);
              return { text: '已请求用试纸测水（试纸窗口会打开）。' + JSON.stringify(water).slice(0, 1800) };
            }
            case 'ps_stash': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'read';
              const readBoth = async (): Promise<string> => {
                const [s, a] = await Promise.all([get('/stash'), get('/afterhour')]);
                return JSON.stringify({ stash: s, afterhour: a }, null, 1);
              };
              if (action === 'read') return { text: await readBoth() };
              if (action === 'afterhour') return { text: JSON.stringify(await get('/afterhour'), null, 1) };
              const k = String(args.k ?? 'inv'), i = Number(args.i ?? 0);
              const to = String(args.to ?? (action === 'move' ? 'pocket1' : 'inv'));
              const sk = String(args.sk ?? 'inv'), si = Number(args.si ?? 0);
              const from = String(args.from ?? 'ground');
              if (action === 'put') await act('/stashput?k=' + enc(k) + '&i=' + i);
              else if (action === 'take') await act('/stashtake?i=' + i + '&to=' + enc(to));
              else if (action === 'restore') await act('/stashrestore');
              else if (action === 'repair') await act('/stashrepair?sk=' + enc(sk) + '&si=' + si);
              else if (action === 'move') await act('/afterhourmove?from=' + enc(from) + '&i=' + i + '&to=' + enc(to));
              else return { text: '未知 action：' + action, failed: true };
              await sleep(1200);
              return { text: await readBoth() };
            }
            case 'ps_ruined': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'info';
              const sk = String(args.sk ?? 'inv'), si = Number(args.si ?? 0);
              if (action === 'compactor') {
                const tk = String(args.tk ?? 'inv'), ti = Number(args.ti ?? 0);
                await act('/compactor?sk=' + enc(sk) + '&si=' + si + '&tk=' + enc(tk) + '&ti=' + ti);
                await sleep(1200);
                return { text: '已请求对目标使用废料工具（' + sk + '[' + si + '] → ' + tk + '[' + ti + ']）。' };
              }
              const m = Number(args.m);
              if (!Number.isFinite(m)) return { text: action + ' 需要 m（报废机器捕获序号）', failed: true };
              const g = Number(args.g ?? 0), i = Number(args.i ?? 0), to = String(args.to ?? 'inv');
              if (action === 'info') {
                await act('/ruinedinfo?m=' + m);
                await sleep(900);
                const [it, ch] = await Promise.all([get('/item?m=' + m), get('/childinv?m=' + m)]);
                return { text: JSON.stringify({ item: it, children: ch }).slice(0, 3200) };
              }
              if (action === 'use') await act('/ruineduse?m=' + m + '&g=' + g + '&i=' + i + '&sk=' + enc(sk) + '&si=' + si);
              else if (action === 'act') {
                const a = String(args.a ?? '');
                if (!a) return { text: 'act 需要 a（动作名）', failed: true };
                await act('/ruinedact?m=' + m + '&g=' + g + '&i=' + i + '&a=' + enc(a) + '&sk=' + enc(sk) + '&si=' + si);
              }
              else if (action === 'take') await act('/ruinedtake?m=' + m + '&g=' + g + '&i=' + i + '&to=' + enc(to));
              else return { text: '未知 action：' + action, failed: true };
              await sleep(1200);
              const ch = await get('/childinv?m=' + m);
              return { text: '已请求 ' + action + '。子库存：' + JSON.stringify(ch).slice(0, 2200) };
            }
            case 'ps_gun': {
              await ensureOnline();
              const action = typeof args.action === 'string' ? args.action : 'read';
              const k = String(args.k ?? 'inv'), i = Number(args.i ?? 0);
              if (action === 'order') return { text: JSON.stringify(await get('/order'), null, 1) };
              if (action === 'read') {
                if (args.m !== undefined) return { text: JSON.stringify(await get('/gun?m=' + Number(args.m)), null, 1) };
                return { text: JSON.stringify(await get('/gun?k=' + enc(k) + '&i=' + i), null, 1) };
              }
              if (action === 'offer') {
                await act('/offer?k=' + enc(k) + '&i=' + i);
                await sleep(1500);
                return { text: '已请求把 ' + k + '[' + i + '] 拿去报价。' };
              }
              const m = Number(args.m);
              if (!Number.isFinite(m)) return { text: action + ' 需要 m（枪/机器的捕获序号）', failed: true };
              if (action === 'act') {
                const a = String(args.act ?? '');
                if (!a) return { text: 'act 需要 act（动作名）', failed: true };
                await act('/gunact?m=' + m + '&act=' + enc(a) + '&k=' + enc(k) + '&i=' + i);
                await sleep(1500);
                return { text: '已请求 ' + a + '。' + JSON.stringify(await get('/gun?m=' + m)).slice(0, 2000) };
              }
              if (action === 'move') {
                const dir = String(args.dir ?? 'in');
                if (dir !== 'in' && dir !== 'out') return { text: 'dir 只能是 in / out', failed: true };
                await act('/gunmove?dir=' + dir + '&m=' + m + '&k=' + enc(k) + '&i=' + i + '&s=' + (args.s === undefined ? -1 : Number(args.s)));
                await sleep(1500);
                return { text: '已请求 ' + dir + '。' + JSON.stringify(await get('/gun?m=' + m)).slice(0, 2000) };
              }
              if (action === 'ammo') return { text: JSON.stringify(await get('/ammo?m=' + m), null, 1) };
              if (action === 'ammoup') {
                const kind = String(args.kind ?? 'speed');
                await act('/ammoup?m=' + m + '&kind=' + enc(kind) + '&k=' + enc(k) + '&i=' + i);
                await sleep(1500);
                return { text: '已请求弹药复装机升级（' + kind + '）。' };
              }
              return { text: '未知 action：' + action, failed: true };
            }
            default:
              return { text: '未实现的工具：' + tool.name, failed: true };
          }
        } catch (e) {
          return fail(e);
        }
      },
    }));

    return {
      id: 'probablystolen',
      // 返回 null 会让宿主整段省略环境提示词；空对象才会把 ENV_PROMPT.md 渲染进前缀。
      envPromptVars: () => ({}),
      tools: () => tools,
      webUi: () => ({
        panels: [],
        invoke: async () => { throw new Error('没有面板'); },
        promptDocs: [
          {
            key: 'worlds.probablystolen.envPrompt',
            title: '深空当铺 · 店长手册',
            description: '店长操作指南（环境提示词模板），包含经营节奏、招客、交易、验货、鉴定、水生意与制作流程。',
            path: ENV_PROMPT_FILE,
            role: 'envPrompt' as const,
          },
        ],
      }),
      async start() {},
      async stop() {},
    };
  },
};

export default PROBABLY_STOLEN;
