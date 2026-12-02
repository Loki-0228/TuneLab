function getScriptInfo() {
    return { name: "选择比对版本…", category: "片段比对", context: "global", id: "l7.comparison.select", version: "1.0.0" };
}
function getInputConfig() {
    const versions = tl.comparison().versions();
    if (!versions.length) throw new Error("请先保存一个比对版本。");
    const choices = [];
    for (const v of versions) choices.push(v.index + " · " + v.label + " · " + v.name);
    return { version: ComboBoxConfig.create(choices) };
}
function main(inputs) {
    const v = tl.comparison().select(parseInt(inputs.version, 10));
    print("当前试听：" + v.label + " · " + v.name);
}
