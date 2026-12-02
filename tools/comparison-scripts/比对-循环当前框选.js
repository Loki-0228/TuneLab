function getScriptInfo() {
    return { name: "循环当前框选", category: "片段比对", context: "global", id: "l7.comparison.loop", defaultGesture: "mod+alt+l", version: "1.0.0" };
}
function main() {
    const c = tl.comparison();
    c.useSelection(); c.play();
    print("已按主时间轴选区循环试听。Ctrl+Alt+B 切换版本；空格暂停并退回。");
}
