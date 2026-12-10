/**
 * 编辑历史（撤销/重做）：泛型实现，条目类型由调用方给。
 *
 * 为什么要独立成模块而不是塞进编辑器 hook：历史有两个容易写坏的地方，
 * 而且坏了都不报错——栈序错乱（撤销跳到两步前）与内存失控（一次大选区快照就把标签页吃掉）。
 * 分离出来后这两条都能用纯数据单测钉死。
 *
 * 条目字节数由 `sizeOf` 算（像素条目 = 快照字节数；文档条目 = 常量估值），
 * 超预算从**最旧**的撤销步骤开始丢：宁可忘掉最老的几步，也不让编辑器卡死。
 */

export interface HistoryOptions<T> {
  /** 最多保留多少步。 */
  maxSteps: number;
  /** 快照总字节上限。 */
  maxBytes: number;
  /** 单条目占多少字节（淘汰用）。 */
  sizeOf: (entry: T) => number;
}

export interface History<T> {
  /** 推入一步（会清空重做分支）。 */
  push(entry: T): void;
  /** 撤销：弹出并返回需要回退到的条目；没有则 undefined。 */
  undo(): T | undefined;
  /** 重做：弹出并返回需要重做到的那条目；没有则 undefined。 */
  redo(): T | undefined;
  canUndo(): boolean;
  canRedo(): boolean;
  depth(): { undo: number; redo: number };
  /** 看一眼下一步撤销 / 重做的条目（不移动栈；菜单标签用）。 */
  peekUndo(): T | undefined;
  peekRedo(): T | undefined;
  /** 丢弃全部历史（换文档时用）。 */
  reset(): void;
  /** 调整字节预算（画幅变化时调：4K 一整层操作 ≈128MB，固定小预算只够撤两三步）。 */
  setMaxBytes(bytes: number): void;
}

export function createHistory<T>(opts: HistoryOptions<T>): History<T> {
  const undoStack: T[] = [];
  const redoStack: T[] = [];
  let bytes = 0;
  let maxBytes = opts.maxBytes;

  const evict = () => {
    while (undoStack.length > opts.maxSteps || (bytes > maxBytes && undoStack.length > 1)) {
      const dropped = undoStack.shift();
      if (dropped === undefined) break;
      bytes -= opts.sizeOf(dropped);
    }
  };

  return {
    setMaxBytes(next) {
      maxBytes = next;
      evict();
    },
    push(entry) {
      undoStack.push(entry);
      bytes += opts.sizeOf(entry);
      redoStack.length = 0;
      evict();
    },
    undo() {
      const entry = undoStack.pop();
      if (entry === undefined) return undefined;
      bytes -= opts.sizeOf(entry);
      redoStack.push(entry);
      return entry;
    },
    redo() {
      const entry = redoStack.pop();
      if (entry === undefined) return undefined;
      undoStack.push(entry);
      bytes += opts.sizeOf(entry);
      return entry;
    },
    canUndo: () => undoStack.length > 0,
    canRedo: () => redoStack.length > 0,
    depth: () => ({ undo: undoStack.length, redo: redoStack.length }),
    peekUndo: () => undoStack[undoStack.length - 1],
    peekRedo: () => redoStack[redoStack.length - 1],
    reset() {
      undoStack.length = 0;
      redoStack.length = 0;
      bytes = 0;
    },
  };
}
