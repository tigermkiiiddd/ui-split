using System;
using System.Collections.Generic;
using System.Linq;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 元素「取哪一部分」的角色定义与推断（单源，§18）。
///
/// ## 为什么需要它
///
/// `Category` 说的是**这是什么**（icon / panel / art_text / character…），
/// `Role` 说的是**我要从中取哪块**。同一个按钮可以取底板、取图标、取文字——
/// 三件的 category 可能分别是 panel / icon / art_text，但它们的裁剪方式、提示词要求完全不同：
///
/// - 取文字（`glyph`）：只保留字形与自带描边，**必须剔除底板**；
/// - 取图标（`icon`）：只保留图标形状，剔除底板与文字；
/// - 取底板（`plate`）：保留底板本体（含边框装饰），**必须剔除压在它上面的图标与文字**；
/// - 整块不拆（`control`）：底板+图标+文字一起保留。
///
/// ## 发光与投影一律不带（2026-11-26 用户定稿）
///
/// 外发光、投影、底座光晕**不属于控件本体**——它们是控件和原背景之间的过渡。
/// 抠出来会变成一圈半透明的矩形污渍，叠到新背景上立刻穿帮。所以每个角色的 keep
/// 都明确要求剔除它们；控件**自身边界以内**的描边、内阴影、渐变才是要留的。
///
/// 真实素材的名字里本来就写明了构成（「共鸣者专用斜切按钮（底板+骑士徽记+星轨装饰）」），
/// 所以**默认策略是拆**：一个按钮拆成 底板 / 图标 / 文字 各自成层，而不是整块端走。
///
/// ## 与分组的关系
///
/// 同一个按钮拆出来的几件共用一个 <see cref="UiSplitElement.Group"/>，**组内 bbox 允许重叠**
/// （它们本来就是同一块区域的不同部分）；跨组仍按原规则拒绝重叠（避免两个按钮互相干扰）。
/// </summary>
public static class UiSplitRoles
{
    /// <summary>字形：只要文字本身（含边界内描边与内阴影），剔除底板、图标、外发光、投影、相邻元素。</summary>
    public const string Glyph = "glyph";
    /// <summary>图标：只要图标形状，剔除底板、文字、底座光晕、外发光、投影。</summary>
    public const string Icon = "icon";
    /// <summary>底板：只要底板/面板本体（含边框、装饰线），剔除上面的图标与文字。</summary>
    public const string Plate = "plate";
    /// <summary>整块控件：底板+图标+文字一起（不拆时用）。</summary>
    public const string Control = "control";
    /// <summary>主体整体：角色/头像/立绘。</summary>
    public const string Subject = "subject";
    /// <summary>背景：不重绘（走背景生成）。</summary>
    public const string Background = "background";

    /// <summary>全部合法角色。</summary>
    public static readonly IReadOnlyList<string> All = new[] { Glyph, Icon, Plate, Control, Subject, Background };

    public static bool IsRole(string? role) => role != null && All.Contains(role, StringComparer.Ordinal);

    /// <summary>
    /// 按 `Category` 推断默认角色（仅当元素没显式给 Role 时用）。
    ///
    /// 推断规则：
    /// - art_text → **glyph**（图片字要字形，不要底板）
    /// - text / dynamic_text / dynamic_number → glyph（虽然它们走文字图层，但角色语义一致）
    /// - icon → **icon**
    /// - panel / ui / progress → **plate**（面板类默认取底板体；要整块请显式给 control）
    /// - character / avatar → **subject**
    /// - other → control（说不清就整块端，最保守）
    /// </summary>
    public static string Infer(string? category) => category switch
    {
        "art_text" => Glyph,
        "text" or "dynamic_text" or "dynamic_number" => Glyph,
        "icon" => Icon,
        "panel" or "ui" or "progress" => Plate,
        "character" or "avatar" => Subject,
        _ => Control,
    };

    // 取实际生效的角色（显式给了就用，否则按 category 推断）原本在这里：
    // `Resolve(UiSplitElement element) => IsRole(element.Role) ? element.Role : Infer(element.Category);`
    // 但 UiSplitElement 属于作业状态模型（UiSplitJob.cs，带 taskId/variantId 身份键），不进共享纯算法层——
    // 此方法由服务层自行持有（原实现见 UiSplitService.SheetRedraw.cs，逻辑就一行，等价于上面注释）。

    /// <summary>
    /// 这个角色的提示词要求（每类一句话，写进 JSON 提示词的 keep 字段）。
    ///
    /// **一句话说清「要什么」，不写过度防御。** 早先版本把「剔除什么」逐项列全
    /// （底板、图标、框线、相邻元素、发光、光晕、投影…），实测反而让模型判不清边界：
    /// 有纹理的装饰底（斜线光纹、星芒）不在列举里，就被当成"该留的"留了下来。
    /// 模型需要的是意图，不是清单——「只保留文字本身」它自己能判。
    /// </summary>
    public static string KeepInstruction(string role) => role switch
    {
        Glyph => "只保留文字本身。",
        Icon => "只保留图标本身。",
        Plate => "只保留底板本身，被挡住的底板区域按周围纹理补全。",
        Control => "保留这一整块（底板、图标、文字一起）。",
        Subject => "只保留角色本身，不要外框和边框装饰。",
        Background => "只保留背景本身。",
        _ => "只保留这个元素本身。",
    };

    /// <summary>
    /// 这个角色是否**必须**把裁切框收紧到内容（而不是外扩留白）。
    ///
    /// glyph / icon 是"从一块底板里抠出一个小东西"，裁切框越紧、模型越容易只看那一块；
    /// plate / control / subject 相反——框要宽一点，切掉边角就补不回来了。
    /// </summary>
    public static bool PrefersTightCrop(string role) => role is Glyph or Icon;

    /// <summary>
    /// 这些角色归哪一族。**族内 keep 指令必须不冲突**，这是分族的唯一依据。
    ///
    /// - `body`：`subject` / `plate` / `control`——都在取「一整块本体」，剔背景、剔相邻；
    /// - `glyph`：取字形，**明确要剔除图标**；
    /// - `icon`：取图标，**明确要剔除文字**；
    /// - `background`：整图级任务，单独一族。
    ///
    /// **glyph 与 icon 绝不能同族**（2026-11-26 修正）：它们的 keep 互相矛盾——
    /// 一个说「保留字形、剔除图标」，另一个说「保留图标、剔除文字」。
    /// 之前把它们并进同一个 detail 族，导致真实批次里文字和喇叭/相机图标挤在同一张表，
    /// 模型要同时执行两条相反指令。这正是「按 role 分批」本来要防的事。
    /// </summary>
    public static string BatchFamily(string role) => role switch
    {
        Subject or Plate or Control => BodyFamily,
        Glyph => GlyphFamily,
        Icon => IconFamily,
        Background => BackgroundFamily,
        _ => GlyphFamily,
    };

    public const string BodyFamily = "body";
    public const string GlyphFamily = "glyph";
    public const string IconFamily = "icon";
    public const string BackgroundFamily = "background";

    /// <summary>
    /// 两个 role 能否进同一批。**唯一判据入口**（禁止在 PlanBatches 里另写一套比较）。
    ///
    /// ## 规则
    ///
    /// - **同 role → 可以**。
    /// - **`subject` × `glyph` / `icon` → 可以**（用户 2026-11-26 要求：头像和文字合批）：
    ///   头像是独立的一整块主体、文字是独立的一小块，两者**区域不嵌套**，
    ///   各自带自己的 `keep`，模型同时处理不冲突——省一次调用。
    /// - **`plate` / `control` × `glyph` / `icon` → 不可以**：本体那类要「保留底板、剔除文字」，
    ///   细节那类要「剔除底板、只留文字」，**正面冲突**。
    /// - **`glyph` × `icon` → 不可以**：一个要剔图标、一个要剔文字，同样正面冲突。
    /// - **`subject` × `plate` / `control` → 不可以**（2026-11-26 修正）：
    ///   两者 keep 虽然不冲突，但**没有合批的理由**，挤一张表反而把头像那一簇填满、
    ///   把随后要合进来的 glyph 挤到别的批去——实测就是这样丢掉了「头像+文字」这个目标。
    ///   头像只和它真正要配对的对象（glyph/icon 这类小元素）合批。
    /// - **`background` × 其它 → 不可以**：整图级任务，和抠件放一起必然串味。
    /// </summary>
    public static bool CanShareBatch(string roleA, string roleB)
    {
        if (string.Equals(roleA, roleB, StringComparison.Ordinal)) return true;
        if (BatchFamily(roleA) == BackgroundFamily || BatchFamily(roleB) == BackgroundFamily) return false;

        // 细节类内部（glyph × icon）正面冲突：各自单独成批。
        if (IsDetail(roleA) && IsDetail(roleB)) return false;

        // 本体类内部（subject × plate × control）不特意合批：
        // 只有「同 role」才合成一片（上面已返回 true），跨 role 一律分开——
        // 让头像留着位置给它真正要配对的 glyph/icon。
        if (IsBody(roleA) && IsBody(roleB)) return false;

        // 剩下的都是「本体 × 细节」：只放行 subject × (glyph|icon)。
        var body = IsBody(roleA) ? roleA : roleB;
        return string.Equals(body, Subject, StringComparison.Ordinal);
    }

    static bool IsBody(string role) => BatchFamily(role) == BodyFamily;
    static bool IsDetail(string role) => BatchFamily(role) is GlyphFamily or IconFamily;
}
