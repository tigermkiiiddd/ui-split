using System.Collections.Generic;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 生成类模型按任务角色解析（AGENTS.md §18）：未显式指定模型时只认声明了角色的模型，
/// 禁止取列表位置第一个。字面量断言——错误文案改了这里必须一起改。
/// </summary>
public class ModelRoleResolutionTest
{
    const string GenerateLayoutPurpose = "按版面出图";
    const string GenerateLayoutLiteral =
        "没有声明按版面出图（ui_generate）的 image 模型：请在 providers.json 把 \"ui_generate\" 加到对应模型的 capabilities.tasks 上，或在界面显式选择模型";

    static ProviderModel Image(string id, params string[] tasks) => new()
    {
        Id = id,
        Type = "image",
        Adapter = "selfhost_image",
        Capabilities = new ModelCapabilities { Tasks = tasks },
    };

    static ProviderConfigBundle Bundle(params ProviderModel[] models)
    {
        var cfg = new ProviderConfigBundle();
        cfg.Apply(new List<Provider>
        {
            new() { ProviderId = "modelscope", DisplayName = "ModelScope", Models = models },
        }, null, new Dictionary<string, string>());
        return cfg;
    }

    [Fact]
    public void Generate_WithQwenFirst_ResolvesMossWhichDeclaresUiGenerate()
    {
        var cfg = Bundle(Image("Qwen/Qwen-Image"), Image("moss-image-t2i", "ui_generate"));

        var (provider, model, err) = cfg.ResolveForRole(null, null, "ui_generate", "image", GenerateLayoutPurpose);

        Assert.Null(err);
        Assert.Equal("moss-image-t2i", model!.Id);
        Assert.Equal("modelscope", provider!.ProviderId);
    }

    [Fact]
    public void Generate_OnlyQwenConfigured_FailsWithExactLiteral()
    {
        var cfg = Bundle(Image("Qwen/Qwen-Image"));

        var (provider, model, err) = cfg.ResolveForRole(null, null, "ui_generate", "image", GenerateLayoutPurpose);

        Assert.Null(provider);
        Assert.Null(model);
        Assert.Equal(GenerateLayoutLiteral, err);
    }

    [Fact]
    public void ResolveForRole_NeverPicksByListPosition()
    {
        // 第一个 image 模型没声明角色 → 不许挑它；只有第二个声明者能被选中。
        var declaredSecond = Bundle(Image("first-undeclared"), Image("second", "ui_generate"));
        var (_, m1, e1) = declaredSecond.ResolveForRole(null, null, "ui_generate", "image", GenerateLayoutPurpose);
        Assert.Null(e1);
        Assert.Equal("second", m1!.Id);

        // 没有任何声明者（即使列表里有好几个 image 模型）→ 明确报错，不取第一个。
        var noneDeclared = Bundle(Image("first"), Image("second"));
        var (p2, m2, e2) = noneDeclared.ResolveForRole(null, null, "ui_generate", "image", GenerateLayoutPurpose);
        Assert.Null(p2);
        Assert.Null(m2);
        Assert.Equal(GenerateLayoutLiteral, e2);
    }

    [Fact]
    public void ResolveForRole_TwoDeclarers_FailsAsAmbiguous()
    {
        var cfg = Bundle(Image("a", "ui_generate"), Image("b", "ui_generate"));

        var (_, model, err) = cfg.ResolveForRole(null, null, "ui_generate", "image", GenerateLayoutPurpose);

        Assert.Null(model);
        Assert.Equal(
            "任务 'ui_generate' 被多个 image 模型声明（modelscope/a, modelscope/b），只允许保留一个（providers.json 的 capabilities.tasks）",
            err);
    }

    [Fact]
    public void ResolvedRoles_AmbiguousRole_Omitted()
    {
        // 非通道闸角色被两个模型声明 = 解析失败，不进表（前端据此不显示能力，不挑一个）。
        var roles = Bundle(Image("a", "ui_generate"), Image("b", "ui_generate")).ResolvedRolesOf();
        Assert.False(roles.ContainsKey("ui_generate"));
    }

    [Fact]
    public void ResolveForRole_ExplicitModelId_IgnoresRoleDeclaration()
    {
        var cfg = Bundle(Image("Qwen/Qwen-Image"), Image("moss-image-t2i", "ui_generate"));

        var (_, model, err) = cfg.ResolveForRole("modelscope", "Qwen/Qwen-Image", "ui_generate", "image", GenerateLayoutPurpose);

        Assert.Null(err);
        Assert.Equal("Qwen/Qwen-Image", model!.Id);
    }
}
