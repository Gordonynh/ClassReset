using System;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;

namespace ClassIsland.ClassReset.Services;

/// <summary>
/// 把「课后复原」挂进 ClassIsland 的自动化行动列表。
/// </summary>
/// <remarks>
/// 三个行动分别对应设置页上的「立即执行 / 演练一次 / 录入桌面基线」。
/// 它们只是宿主里的一个入口——触发之后照样弹倒计时、照样可取消，
/// 白名单和基线身份绑定也一条不少，自动化不改变任何安全语义。
/// <para/>
/// 在自动化设置页里选中本行动后可以手动「运行」一次，
/// 也可以配合「调用 Uri 时」「从托盘菜单运行时」「收到信号时」等触发器组成规则集。
/// </remarks>
[ActionInfo("gordon.classreset.run", "执行课后复原", "\ue768")]
internal sealed class RunResetAction(ClassResetService reset) : ActionBase
{
    protected override Task OnInvoke()
    {
        reset.RunNow();
        return Task.CompletedTask;
    }
}

/// <summary>自动化里的「演练一次」：只报告，不动手。</summary>
[ActionInfo("gordon.classreset.preview", "课后复原 · 演练一次", "\ue7b3")]
internal sealed class PreviewResetAction(ClassResetService reset) : ActionBase
{
    protected override Task OnInvoke()
    {
        reset.Preview();
        return Task.CompletedTask;
    }
}

/// <summary>自动化里的「录入桌面基线」。</summary>
[ActionInfo("gordon.classreset.capture", "课后复原 · 录入桌面基线", "\ue8a5")]
internal sealed class CaptureBaselineAction(ClassResetService reset) : ActionBase
{
    protected override Task OnInvoke()
    {
        reset.CaptureBaseline();
        return Task.CompletedTask;
    }
}
