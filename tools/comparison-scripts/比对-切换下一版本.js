function getScriptInfo() {
    return { name: "切换下一版本", category: "片段比对", context: "global", id: "l7.comparison.next", defaultGesture: "mod+alt+b", version: "1.0.0" };
}
function main() {
    const v = tl.comparison().next();
    print("当前试听：" + v.label + " · " + v.name);
}
