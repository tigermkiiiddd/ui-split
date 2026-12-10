# 游戏界面分类学（Screen Taxonomy）

按项目需要选用，**不要默认全量堆满**。部分分类整理自 guiguiyan930-source/game-ui-design-workflow（MIT）。

拆层场景用法：拿到一张 UI 成图，先用本分类定位它是哪类界面 → 每类有典型布局与组件预期（见 `screen-anatomy.md`）→ 再推断层结构。

## 十一大类

- **Entry 入口**：splash、login、announcement 公告、server-select 选服、character-create 建角色、opening-story 开场剧情、tutorial-overlay 教程
- **Core 核心**：home 主城、quest 任务、preparation 备战、stage-select 选关、battle-hud 战斗 HUD、pause 暂停、fail-revive 复活、settlement 结算
- **Growth 养成**：inventory 背包、character 角色、equipment 装备、skills 技能、ascension 突破、companion 伙伴、achievement 成就、codex 图鉴
- **Economy 经济**：shop 商店、gacha 抽卡、battle-pass 通行证、subscription 订阅、currency-exchange 兑换、ad-reward 广告奖励
- **LiveOps 运营**：sign-in 签到、daily-weekly 日常周常、event-hub 活动中心、limited-challenge 限时挑战、seasonal 赛季、returner 回归
- **Social 社交**：friends 好友、guild 公会、guild-activity 公会活动、chat 聊天、mail 邮件、player-profile 玩家档案
- **Competition 竞争**：pvp-lobby、matchmaking 匹配、leaderboard 排行、match-history 对局记录、season-summary 赛季总结、tournament 锦标赛
- **Strategy 策略**：formation 编队、deck-builder 卡组、loadout 配装、talent-planner 天赋、ai-tactics 自动策略
- **Expression 表达**：wardrobe 外观、housing 家园、photo-mode 拍照、replay 回放、user-content UGC
- **Support 支持**：settings 设置、controls 按键、accessibility 无障碍、account 账号、customer-support 客服、redeem-code 兑换码

## 页面取舍五问（每类不都要，按核心循环选）

1. 它服务于哪段玩家循环的转换？
2. 这页的主操作是什么（1~3 个）？
3. 首发必备（must-have）、玩法深度（genre-specific）、还是可选留存（optional）？
4. 能不能合并进另一页而不藏起高频操作？
5. 它需要哪些状态（空/锁定/过期/断网/资源不足）？

## 组件状态的完备清单（同一组件的状态帧，拆层时别当新图层）

`default` 默认 / `loading` 加载 / `empty` 空 / `locked` 锁定 / `claimable` 可领取 / `cooldown` 冷却中 / `error` 错误 / `insufficient-resource` 资源不足

——一张成图里同一按钮出现多种样态，是**状态帧**（同一组件的变体），不是设计不一致；拆层时归到同一组件名下（`btn_claim` / `btn_claim_claimable` / `btn_claim_claimed`）。
