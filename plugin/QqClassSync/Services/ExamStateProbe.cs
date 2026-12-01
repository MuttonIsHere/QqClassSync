using System.Reflection;
using ClassIsland.Shared;

namespace QqClassSync.Services;

/// <summary>
/// 读取「小橙看班联动」的考试状态。
///
/// 两个插件约定不互相引用 DLL（否则版本一变就一起坏），所以这里按类型名反射：
/// 在已加载程序集里找 <c>XiaoChengLink.Monitoring.ExamModeState</c>，
/// 再从宿主 DI 容器取它的单例，读 <c>IsActive</c>。
///
/// 取不到（没装 / 版本不匹配）就返回 false，不影响调课主流程。
/// </summary>
public static class ExamStateProbe
{
    private const string TypeName = "XiaoChengLink.Monitoring.ExamModeState";

    public static bool IsActive()
    {
        var type = FindType();
        if (type is null)
        {
            return false;
        }

        try
        {
            var instance = IAppHost.Host?.Services.GetService(type);
            if (instance is null)
            {
                return false;
            }

            return type.GetProperty("IsActive", BindingFlags.Public | BindingFlags.Instance)
                       ?.GetValue(instance) is true;
        }
        catch
        {
            // 反射失败只代表「拿不到状态」，按未考试处理。
            return false;
        }
    }

    private static Type? FindType()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var type = assembly.GetType(TypeName, throwOnError: false);
                if (type is not null)
                {
                    return type;
                }
            }
            catch
            {
                // 动态程序集可能不让枚举，跳过。
            }
        }

        return null;
    }
}
