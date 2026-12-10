import type { LayerDoc } from "./layerDoc";

type Layer = LayerDoc["layers"][number];

/**
 * 草稿 CAS 冲突的三方合并（人的一步不丢）。
 *
 * - base：本端上次确认写入后端的文档（存储形态）；
 * - local：本端这一步要推的文档（存储形态）；
 * - server：冲突后从后端重取的最新文档（别人——主要是 agent——可能已在别的图层上推过步）。
 *
 * 规则（逐图层，按图层 id）：
 * 1. 只有本地改了（相对 base）→ 取本地（新增 / 修改 / 删除都按本地）。
 * 2. 只有别处改了 → 取最新（server）。
 * 3. 两边都改了且结果不一样 → **以本地为准**（人优先），并记入 conflicts（图层名），调用方提示。
 * 4. 都没改 → 取最新。
 * 文档级：canvas 只在本地改了时取本地；图层顺序只在本地改了顺序时取本地，否则取最新顺序；
 * 最新文档里新增的图层（本地没有、base 也没有）保留在最新顺序的位置。
 */
export interface StepMergeResult {
  doc: LayerDoc;
  conflicts: string[];
}

export function mergeStepDoc(base: LayerDoc, local: LayerDoc, server: LayerDoc): StepMergeResult {
  const ser = (l: Layer | undefined): string | null => (l ? JSON.stringify(l) : null);
  const baseById = new Map(base.layers.map((l) => [l.id, l]));
  const localById = new Map(local.layers.map((l) => [l.id, l]));
  const serverById = new Map(server.layers.map((l) => [l.id, l]));
  const ids = new Set([...baseById.keys(), ...localById.keys(), ...serverById.keys()]);

  const conflicts: string[] = [];
  const picked = new Map<string, Layer | null>();
  for (const id of ids) {
    const b = ser(baseById.get(id));
    const l = ser(localById.get(id));
    const s = ser(serverById.get(id));
    const localChanged = l !== b;
    const serverChanged = s !== b;
    if (localChanged && serverChanged && l !== s) {
      const name = localById.get(id)?.name ?? serverById.get(id)?.name ?? id;
      conflicts.push(name);
      picked.set(id, localById.get(id) ?? null);
    } else if (localChanged) {
      picked.set(id, localById.get(id) ?? null);
    } else {
      picked.set(id, serverById.get(id) ?? null);
    }
  }

  const baseOrder = base.layers.map((l) => l.id).join("|");
  const localOrder = local.layers.map((l) => l.id).join("|");
  const orderSource = localOrder !== baseOrder ? local.layers : server.layers;
  const layers: Layer[] = [];
  const seen = new Set<string>();
  for (const src of orderSource) {
    const p = picked.get(src.id);
    if (p && !seen.has(src.id)) {
      layers.push(p);
      seen.add(src.id);
    }
  }
  // 最新文档里新增、而顺序源没列出的图层（以及本地新增但顺序源没有的）补在末尾，保证不丢
  for (const id of ids) {
    const p = picked.get(id);
    if (p && !seen.has(id)) {
      layers.push(p);
      seen.add(id);
    }
  }

  const canvasChanged = JSON.stringify(local.canvas) !== JSON.stringify(base.canvas);
  const canvas = canvasChanged ? local.canvas : server.canvas;
  const selectedId = layers.some((l) => l.id === local.selectedId) ? local.selectedId : server.selectedId;
  return { doc: { ...server, canvas, layers, selectedId }, conflicts };
}
