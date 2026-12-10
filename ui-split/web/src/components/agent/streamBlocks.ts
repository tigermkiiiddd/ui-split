/** 流式文本分块阈值（字符）：超过即在下一个换行处封块。 */
export const STREAM_BLOCK_CHARS = 2000;

/**
 * 把只增不减的流式文本切成「已封块 + 尾块」。
 *
 * 为什么切：流式卡每 100ms 把整段文本重写进一个文本节点，浏览器要把整段重新排版——
 * 成本随已流出的长度线性涨（实测 8 万字的思考每次刷新 12ms+，且每秒 10 次）。
 * 切块后已封块的字符串不再变，对应 DOM 不被触碰，每次刷新只重排尾块，成本与总长无关。
 *
 * 切点只取决于前缀（从头扫、每过阈值在下一个换行后封块），所以文本追加时
 * 先前的封块逐字不变——上层按下标作 key 即可命中 memo。
 * 封块以换行结尾：块级元素自身收行，末尾换行不额外占行，排版与整段渲染一致。
 */
export function splitStreamBlocks(text: string, size: number = STREAM_BLOCK_CHARS): { frozen: string[]; tail: string } {
  const frozen: string[] = [];
  let start = 0;
  while (text.length - start > size) {
    const nl = text.indexOf("\n", start + size);
    if (nl < 0) break;
    frozen.push(text.slice(start, nl + 1));
    start = nl + 1;
  }
  return { frozen, tail: start === 0 ? text : text.slice(start) };
}
