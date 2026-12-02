function getScriptInfo() {
    return { name: "结束比对，回到工程播放", category: "片段比对", context: "global", id: "l7.comparison.exit", defaultGesture: "mod+alt+e", version: "1.0.0" };
}
function main() {
    tl.comparison().exit();
    print("已结束比对。快照轨保持静音，原轨的静音、独奏和音源设置保留原值。");
}
