using System.Threading;
using System.Threading.Tasks;
using TuneLab.SDK;
using System.Collections.Generic;

namespace TuneLab.Agent;

internal sealed record AgentToolOutput(string Text, IReadOnlyList<AgentContentPart>? Images = null);

// 一个 agent 工具：对模型的声明（名称/描述/参数 schema）+ 执行入口。
// 执行结果为文本及可选图片分片；失败仍给错误说明，让模型自行重试/调整。
internal interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    // 参数的 JSON Schema 文本；适配器把它填进各家的 tool/function 定义。
    string ParametersJsonSchema { get; }

    Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken);

    // 老工具自然退化成文本；有图片的工具覆盖此入口，避免把 base64 当正文交给模型。
    async Task<AgentToolOutput> ExecuteWithContentAsync(string argumentsJson, CancellationToken cancellationToken)
        => new(await ExecuteAsync(argumentsJson, cancellationToken));

    // 便捷：把工具声明转成发给模型的 schema。
    AgentToolSchema ToSchema() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = ParametersJsonSchema,
    };
}
