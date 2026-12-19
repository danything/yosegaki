// 描画の小さな道具。フレームワークは使わず、部品は自分の DOM を持ち続けて
// 変わったところだけ書き換える (フォーカスや入力中の文字を失わないため)。

type Value = string | number | boolean | null | undefined;
type Props = Record<string, Value | ((ev: never) => void)>;

/** 要素を作る。on で始まる関数はイベント、それ以外は属性 */
export function h<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  props?: Props | null,
  ...children: (Node | string)[]
): HTMLElementTagNameMap[K] {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (typeof v === "function")
      el.addEventListener(k.slice(2), v as EventListener);
    else attr(el, k, v);
  }
  el.append(...children);
  return el;
}

/** 属性を変わったときだけ書く。null・undefined・false で外し、true は空文字 */
export function attr(el: Element, name: string, v: Value): void {
  if (v == null || v === false) {
    if (el.hasAttribute(name)) el.removeAttribute(name);
    return;
  }
  const s = v === true ? "" : String(v);
  if (el.getAttribute(name) !== s) el.setAttribute(name, s);
}

/** class を base と、真になっているフラグの並びにする */
export function cls(
  el: Element,
  base: string,
  flags: Record<string, unknown>,
): void {
  let s = base;
  for (const k in flags) if (flags[k]) s += ` ${k}`;
  if (el.className !== s) el.className = s;
}

/** テキストノードか要素の文字を変わったときだけ書く */
export function text(node: Node, s: string): void {
  if (node.textContent !== s) node.textContent = s;
}

const gaps = new WeakMap<Node, Text[]>();

/**
 * parent の子を list の並びにそろえる (偽の値は飛ばす)。要らないものを先に外し、
 * 並びが違うところだけ動かすので、そのまま残る要素はフォーカスを失わない。
 * gap なら間に空白を挟む (CSS を差さないときに、前の版と同じく語が離れて見える)
 */
export function place(
  parent: Node,
  list: (Node | null | undefined | false | "")[],
  gap = true,
): void {
  let want = list.filter((n): n is Node => !!n);
  if (gap && want.length > 1) {
    let spaces = gaps.get(parent);
    if (!spaces) gaps.set(parent, (spaces = []));
    const s = spaces;
    want = want.flatMap((n, i) =>
      i === 0 ? [n] : [(s[i - 1] ??= document.createTextNode(" ")), n],
    );
  }
  const keep = new Set(want);
  // childNodes は外すと縮むので写してから回す
  for (const n of Array.from(parent.childNodes)) if (!keep.has(n)) n.remove();
  want.forEach((n, i) => {
    const cur = parent.childNodes[i] ?? null;
    if (cur !== n) parent.insertBefore(n, cur);
  });
}

export interface Part<T> {
  el: Node;
  update(x: T): void;
  destroy(): void;
}

/** id で引き当てて部品を使い回す。消えたものは destroy する。戻り値は並べる要素 */
export function keyed<T extends { id: number }, P extends Part<T>>(
  parts: Map<number, P>,
  items: T[],
  make: (x: T) => P,
): Node[] {
  const next = new Map<number, P>();
  for (const x of items) {
    if (next.has(x.id)) continue;
    let p = parts.get(x.id);
    if (p) p.update(x);
    else {
      p = make(x);
      p.update(x);
    }
    parts.delete(x.id);
    next.set(x.id, p);
  }
  for (const p of parts.values()) p.destroy();
  parts.clear();
  for (const [k, p] of next) parts.set(k, p);
  return [...next.values()].map((p) => p.el);
}
