namespace Guanlan;

public partial class App
{
#if LITE_EDITION
    /// <summary>便携精简版：仅屏幕监控与历史查看，不含应用锁/加密与摄像头功能</summary>
    public static readonly bool IsLiteEdition = true;
#else
    /// <summary>完整版（安装版）：屏幕监控 + 摄像头监控 + 应用锁与全量加密</summary>
    public static readonly bool IsLiteEdition = false;
#endif
}
