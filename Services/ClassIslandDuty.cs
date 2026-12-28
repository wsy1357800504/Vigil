using Guanlan.Models;

namespace Guanlan.Services;

/// <summary>
/// 课表值守：除上课外全时段自动值守。
/// 依据 ClassIsland 课表计算当前时刻是否应处于值守状态：
/// - 上课（含每节课开始前 N 分钟提前停止）→ 暂停值守；
/// - 课间 → 恢复值守；
/// - 放学（当日最后一节课结束）后延迟 M 分钟 → 开始值守，直至次日第一节课前 N 分钟；
/// - 未检测到课表 / 今日无课时全天值守（建议搭配 ClassIsland 集控使用以获取稳定课表）。
/// </summary>
public static class ClassIslandDuty
{
    /// <summary>
    /// 判定当前时刻课表值守是否应开启。
    /// </summary>
    /// <param name="now">当前时间</param>
    /// <param name="stopBeforeClassMinutes">每节课开始前提前停止值守的分钟数</param>
    /// <param name="startAfterSchoolMinutes">放学（最后一节课结束）后延迟开始值守的分钟数</param>
    /// <param name="reason">当前状态的文字说明（用于任务卡片 / 日志）</param>
    public static bool IsActive(DateTime now, int stopBeforeClassMinutes, int startAfterSchoolMinutes, out string reason)
    {
        reason = "";
        try
        {
            var st = ClassIslandService.GetStatus();
            if (!st.Found || st.Periods.Count == 0)
            {
                reason = "未检测到课表，全天值守";
                return true;
            }

            var classes = st.Periods.Where(p => p.Type == 0).OrderBy(p => p.Start).ToList();
            if (classes.Count == 0)
            {
                reason = "今日无课，全天值守";
                return true;
            }

            var t = now.TimeOfDay;
            var stopBefore = TimeSpan.FromMinutes(Math.Max(0, stopBeforeClassMinutes));
            var startDelay = TimeSpan.FromMinutes(Math.Max(0, startAfterSchoolMinutes));

            // 每节课：开始前 N 分钟 → 下课，暂停值守
            foreach (var c in classes)
            {
                if (t >= c.Start - stopBefore && t < c.End)
                {
                    reason = $"上课中 {c.Start:hh\\:mm}-{c.End:hh\\:mm}，值守暂停";
                    return false;
                }
            }

            // 放学（最后一节课结束）后延迟 M 分钟再开始值守
            var last = classes[^1];
            if (t >= last.End && t < last.End + startDelay)
            {
                reason = $"放学后延迟 {Math.Max(0, startAfterSchoolMinutes)} 分钟再值守";
                return false;
            }

            var next = classes.FirstOrDefault(c => c.Start > t);
            reason = next != null
                ? $"课间 / 课前值守中（下一节 {next.Start:hh\\:mm}）"
                : "放学值守中";
            return true;
        }
        catch
        {
            reason = "课表读取异常，全天值守";
            return true;
        }
    }

    /// <summary>简版判定（不含说明文字）。</summary>
    public static bool IsActive(DateTime now, int stopBeforeClassMinutes, int startAfterSchoolMinutes)
        => IsActive(now, stopBeforeClassMinutes, startAfterSchoolMinutes, out _);
}
