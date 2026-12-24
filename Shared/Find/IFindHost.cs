namespace MultiSerialTool.Shared.Find;

/// <summary>
/// 页面查找宿主：主窗口按当前页面把 Ctrl+F 交给对应工作区处理，
/// 避免多个协议页共用同一个查找入口时搜错页面。
/// </summary>
public interface IFindHost
{
    /// <summary>打开（或激活）本页的查找弹窗</summary>
    void OpenFind();

    /// <summary>关闭本页的查找弹窗并清理过滤/高亮</summary>
    void CloseFind();
}
