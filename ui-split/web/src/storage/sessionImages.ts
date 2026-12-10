/**
 * 看图附图不进本地会话备份（与后端 `AgentSessionOps.StripImagesForLog` 同一口径、同一占位文本）。
 *
 * 占位文本的唯一出处是后端 `Core/Agent/AgentSessionOps.cs` 的 `ImageOmittedText`；这里是前端副本，
 * 由后端测试 `ProjectFileTest.ImageOmittedText_MatchesWebCopy` 钉住两边一致。
 */
export const IMAGE_OMITTED_TEXT = "[图片已省略：看图工具当时返回的图。需要再看就重新调用该工具。]"; // i18n-exempt: 模型侧占位文本，与后端同源（协议文本，不随界面语言变）

function isImagePart(part: unknown): boolean {
  return typeof part === "object" && part !== null && (part as { type?: unknown }).type === "image_url";
}

/** 一条 LLM 消息：content 数组里的 image_url 部件换成占位文本，其余原样；无图时原样返回同一引用。 */
function stripMessageImages(message: unknown): unknown {
  const content = (message as { content?: unknown } | null)?.content;
  if (!Array.isArray(content) || !content.some(isImagePart)) return message;
  const parts = content.map((p) => (isImagePart(p) ? { type: "text", text: IMAGE_OMITTED_TEXT } : p));
  return { ...(message as object), content: parts };
}

/**
 * 旧会话行（每会话一条，携带 screenId）→ 与后端 sessions.json 同形的原文，且已剥离看图附图。
 * 只在一次性迁移时调用（在 Worker 里跑，不占主线程）。
 */
export function sessionsJsonWithoutImages(rows: ReadonlyArray<{ screenId?: unknown }>): string {
  const sessions = rows.map(({ screenId, ...s }) => {
    void screenId;
    const row = s as { llm?: unknown };
    return Array.isArray(row.llm) ? { ...s, llm: row.llm.map(stripMessageImages) } : s;
  });
  return JSON.stringify({ sessions });
}
