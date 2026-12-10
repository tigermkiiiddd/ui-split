import { createElement, useState } from "react";
import { AgentChatView } from "../../agent/AgentChatView";
import { useAgentConversationAvailable } from "../../agent/AgentConversationContext";
import { loadLayerEditorAgentVisible, saveLayerEditorAgentVisible } from "../../../session";
import { msg } from "../../../i18n/messages";
import type { PluginContribution } from "../shell/contract";

/**
 * 「Agent」插件：面板坞的**切换视图**（ui-split 2026-11-28 用户定稿「切换」——右栏一块区域，
 * 面板 ↔ Agent 两个视图来回切，不是并列分栏、不是同列挤堆）。
 * Agent 开着时独占整列坞（原版 2026-11-11 口径），关掉切回属性/颜色/参考图/图层/拆层。
 * 「窗口 → Agent 对话」是切换命令；**缺省 Agent 优先**（产品目标=agent 驱动拆层，右栏缺省停在对话）。
 *
 * 显隐只关乎本插件（不进文档、不进内核），由插件自己持有并记住上次的选择。
 * 外层没有对话可挂（单独挂载的编辑器、测试）就什么都不登记：没有承载的入口不展示。
 */
export function useAgentPlugin(): PluginContribution {
  const available = useAgentConversationAvailable();
  const [visible, setVisible] = useState(() => loadLayerEditorAgentVisible());
  return agentContribution({
    available,
    visible,
    setVisible: (next) => {
      setVisible(next);
      saveLayerEditorAgentVisible(next);
    },
  });
}

/** 登记内容（纯函数，装配测试直接用）。 */
export function agentContribution(keys: {
  available: boolean;
  visible: boolean;
  setVisible: (visible: boolean) => void;
}): PluginContribution {
  if (!keys.available) return {};
  return {
    commands: [
      {
        id: "window.agent",
        title: msg().layerEditor.plugins.agent.chat,
        menu: { id: "window", group: 1, order: 1 },
        checked: keys.visible,
        hint: keys.visible ? msg().layerEditor.plugins.agent.hideHint : msg().layerEditor.plugins.agent.showHint,
        run: () => keys.setVisible(!keys.visible),
      },
    ],
    panels: keys.visible
      ? [
          {
            id: "agent",
            title: "Agent",
            order: 50,
            grow: true,
            // 切换视图：Agent 开着就整列都给对话，关掉切回工具面板（2026-11-28「切换」定稿=原版独占口径）
            exclusive: true,
            render: () => createElement("div", { className: "le-agent-panel" }, createElement(AgentChatView)),
          },
        ]
      : [],
  };
}
