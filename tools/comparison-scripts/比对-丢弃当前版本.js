function getScriptInfo() {
    return { name: "丢弃当前比对版本", category: "片段比对", context: "global", id: "l7.comparison.discard", defaultGesture: "mod+alt+backspace", version: "1.0.0" };
}
function main() {
    tl.comparison().discard();
    print("已丢弃当前比对轨。Ctrl+Z 可恢复轨道及声音文件。");
}
