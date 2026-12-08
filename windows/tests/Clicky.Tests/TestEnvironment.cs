using System.Runtime.CompilerServices;

namespace Clicky.Tests;

internal static class TestEnvironment
{
    /// <summary>
    /// Runs before any test: Clicky's debug log goes to a temp file, so fake turns
    /// never fill the user's <c>%APPDATA%\Clicky\debug.log</c> (right-click reports quote its tail).
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLICKY_DEBUG_LOG")))
            Environment.SetEnvironmentVariable("CLICKY_DEBUG_LOG",
                Path.Combine(Path.GetTempPath(), "clicky-tests", "debug.log"));

        // An empty knowledge folder of the suite's own: the user's notes (app maps included)
        // would otherwise end up in every prompt the tests compare.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLICKY_KNOWLEDGE_DIR")))
            Environment.SetEnvironmentVariable("CLICKY_KNOWLEDGE_DIR",
                Path.Combine(Path.GetTempPath(), "clicky-tests", "knowledge-" + Environment.ProcessId));

        // Likewise the user's Claude skills: settings and agent prompts in tests must not list them.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLICKY_SKILLS_DIR")))
            Environment.SetEnvironmentVariable("CLICKY_SKILLS_DIR",
                Path.Combine(Path.GetTempPath(), "clicky-tests", "skills-" + Environment.ProcessId));
    }
}
