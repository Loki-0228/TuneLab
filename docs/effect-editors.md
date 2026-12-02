# 自定义效果器内嵌界面

SDK 1.2（尚未发布）提供可选 IEffectSynthesisEditor，位于 TuneLab.SDK.Avalonia 程序集。效果器仍以 type: effect 注册并实现 IEffectSynthesisEngine；基础音频 SDK 不依赖界面框架。原生界面插件额外引用 UI 契约，不把 SDK 或 Avalonia DLL 打进包。

CreateEditorAsync(instanceId, properties, completed) 创建普通 Avalonia Control。新重载还传 selectedNoteRanges（开窗时冻结的音符范围，全局秒）；它用于定位和缩放，不能作为效果处理范围的隐式限制。旧实现默认转发原重载，保持兼容。

宿主内嵌到主编辑区、保留侧栏，不产生新窗口。completed(newProperties) 提交、completed(null) 取消；宿主检查实例与参数仍有效后统一提交，支持撤销与保存。控件脱离后 Dispose（若实现）；切换工程取消正在进行的编辑。多选片段不开放该界面。

IEffectSynthesisContext.InstanceId 是当前进程唯一身份，同一效果器的多段会话共享；PartStartTime 是 part 内容原点的全局秒位置。仅数据线程读活视图，worker 使用已物化值和音频副本。

可选 ReconcileEditorProperties 在音频处理完成后返回清理后的参数快照；InvalidateEditorProperties 在上游段移除时收到相对 part 原点的秒范围。默认均保留原参数。宿主负责把返回值写入数据层并提交，插件不直接写工程。

频谱检修 1.1 为每段操作保存源音频几何、采样率及 SHA256。音频重新提交或销毁时取消对应段落的旧修改；分段操作分别保存，其他段落保留。输入内容或位置不同的旧记录不参与处理。上游更新时关闭正在编辑的旧快照，防止写回错位。1.0 无指纹记录不再自动恢复。

ABI AssemblyVersion 保持 2.0.0.0，所有加性签名登记在 PublicAPI.Unshipped.txt。界面影响效果器属性面板及主编辑区；发版前更新手册截图 sidebar-part-properties。
