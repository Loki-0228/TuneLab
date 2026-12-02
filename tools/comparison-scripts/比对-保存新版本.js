function getScriptInfo() {
    return { name: "保存选中音符为新版本", category: "片段比对", context: "global", id: "l7.comparison.capture", defaultGesture: "mod+alt+a", version: "1.1.0" };
}
function main() {
    const v = tl.comparison().captureSelectedNotes();
    print("已保存比对 " + v.label + "：选中音符及完整编辑数据（" + v.duration.toFixed(3) + " 秒）。编辑对应版本的 MIDI 轨，合成完成后试听缓存自动更新。");
}
