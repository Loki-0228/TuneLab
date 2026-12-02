function getScriptInfo() {
    return { name: "保存音频／编排选区为新版本", category: "片段比对", context: "global", id: "l7.comparison.captureRange", version: "1.1.0" };
}
function main() {
    const v = tl.comparison().captureRange();
    print("已保存比对 " + v.label + "：" + v.name + "，包含可编辑轨与试听缓存。");
}
