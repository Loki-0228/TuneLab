using Avalonia.Controls;
using TuneLab.Foundation;

namespace TuneLab.SDK;

// 可选的原生内嵌编辑能力。单独的 UI 契约程序集，基础音频 SDK 不依赖 UI 框架。
// 在 UI 线程创建控件；instanceId 与合成上下文相同，仅本进程有效。
// completed(newProperties) 提交，completed(null) 取消。控件移出后宿主 Dispose（若实现 IDisposable）。
// 参数快照由宿主统一提交到撤销栈；插件不持有、也不直接修改工程活数据。
public interface IEffectSynthesisEditor
{
    Task<Control?> CreateEditorAsync(string instanceId, PropertyObject properties, Action<PropertyObject?> completed)
        => Task.FromResult<Control?>(null);

    // 开窗时冻结的音符时间区间（全局秒），用于初始定位，不限制效果处理范围。
    // 旧编辑器默认转发原入口，保持二进制兼容。
    Task<Control?> CreateEditorAsync(string instanceId, PropertyObject properties,
        IReadOnlyList<SynthesisRange> selectedNoteRanges, Action<PropertyObject?> completed)
        => CreateEditorAsync(instanceId, properties, completed);

    // 宿主在音频处理完成后询问是否有失效的编辑记录需要清除；默认保留全部参数。
    PropertyObject ReconcileEditorProperties(string instanceId, PropertyObject properties) => properties;

    // 上游段被销毁、等待重新合成时清理旧编辑；范围相对 part 内容原点，以秒计。
    PropertyObject InvalidateEditorProperties(string instanceId, PropertyObject properties, SynthesisRange inputRange) => properties;
}
