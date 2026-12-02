namespace TuneLab.Agent;

// 内置与外部 AI 共用的行为约定；具体 API/脚本示例由当前脚本速查与手册章节提供。
internal static class AgentComparisonWorkflow
{
    internal const string ManualSection = "ai-comparison-workflow";
    internal const string Guidance =
        "Comparison-first editing workflow: for user-requested changes that affect the sound, follow the manual section " + ManualSection +
        " and the current script API unless the user explicitly requests otherwise. Establish the exact selected-note or explicitly requested time/track scope; " +
        "preserve an editable before-change baseline A, create an independent candidate B, and apply changes only to B's editable content. " +
        "Preserve MIDI notes, pitch, phonemes, automation, vibrato, source/engine, effects and properties; audition WAV files are derived caches, not the editable archive. " +
        "Keep the original, baseline and earlier candidates intact; add separately named candidates for further alternatives, and delete or replace versions only when requested. " +
        "Use version identities and fresh editable-track handles from the documented comparison API, not guessed track names/numbers or the original current part. " +
        "Compare the same phrase at the same relative playback position and similar listening level, with looping and pause-return; report synthesis/audition as pending until actually checked. " +
        "Describe the audible goal, edited version and concrete changes, then let the user choose which candidate to keep. " +
        "Read-only inspection and non-audible bookkeeping leave comparison tracks alone. Follow the existing write authorization and save only when asked. ";
}
