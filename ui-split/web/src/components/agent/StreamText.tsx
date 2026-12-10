import { memo } from "react";
import { splitStreamBlocks } from "./streamBlocks";

/** 已封块：字符串不再变，memo 短路后 DOM 不被触碰。 */
const FrozenBlock = memo(function FrozenBlock({ text, className }: { text: string; className?: string }) {
  return <div className={className}>{text}</div>;
});

/**
 * 流式文本（主 Agent 流式卡与子代理段尾共用）：已封块各占一个块级元素，
 * 每次 token 刷新只重写尾块——排版成本与已流出的总长无关（切块口径见 streamBlocks）。
 * 尾块用行内元素，紧随其后的光标仍贴在最后一个字后面。
 */
export function StreamText({ text, className }: { text: string; className?: string }) {
  const { frozen, tail } = splitStreamBlocks(text);
  return (
    <>
      {frozen.map((block, i) => (
        <FrozenBlock key={i} text={block} className={className} />
      ))}
      <span className={className}>{tail}</span>
    </>
  );
}
