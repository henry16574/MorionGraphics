namespace Morion.Graphics;

/// <summary>
/// 宣告外掛組件的編譯期自動初始化入口。
/// 由隨 <c>Morion.Graphics</c> 內附的 Roslyn 增量原始碼產生器（<c>Morion.Graphics.SourceGen</c>）於編譯期探索，
/// 並在使用端組件產生單一零反射、NativeAOT 安全的 <c>[ModuleInitializer]</c> 依序呼叫 <see cref="MethodName"/>
/// （預設呼叫不覆寫既有實作的 <c>RegisterIfUnset</c>）。
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class MorionPluginInitializerAttribute : Attribute
{
    /// <summary>建立組件層級的外掛自動初始化宣告。</summary>
    /// <param name="initializerType">具公開靜態初始化方法的公開非泛型型別。</param>
    /// <param name="methodName">公開、靜態、無參數且非泛型的初始化方法名稱（預設 <c>"RegisterIfUnset"</c>）。</param>
    /// <param name="order">初始化順序（數值越小越先執行，預設 <c>0</c>）。</param>
    public MorionPluginInitializerAttribute(
        Type initializerType,
        string methodName = "RegisterIfUnset",
        int order = 0)
    {
        ArgumentNullException.ThrowIfNull(initializerType);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
        InitializerType = initializerType;
        MethodName = methodName;
        Order = order;
    }

    /// <summary>取得包含初始化方法的公開型別。</summary>
    public Type InitializerType { get; }

    /// <summary>取得公開靜態無參數的初始化方法名稱。</summary>
    public string MethodName { get; }

    /// <summary>取得初始化執行順序（數值越小越先執行）。</summary>
    public int Order { get; }
}
