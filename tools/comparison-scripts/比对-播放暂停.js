function getScriptInfo() {
    return { name: "比对播放 / 暂停", category: "片段比对", context: "global", id: "l7.comparison.playPause", defaultGesture: "mod+alt+p", version: "1.0.0" };
}
function main() {
    const c = tl.comparison();
    if (tl.playhead().playing) { c.pause(); print("比对已暂停，退回本轮播放起点。"); }
    else { c.play(); print("正在循环试听比对版本。"); }
}
