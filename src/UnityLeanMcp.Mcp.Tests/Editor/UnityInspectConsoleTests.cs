using System;
using UnityEditor;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Collection("CommandGate")]
[Trait("Category", "Unit")]
public class UnityInspectConsoleTests
{
    private const int ModeError = 1 << 0;
    private const int ModeAssert = 1 << 1;
    private const int ModeLog = 1 << 2;
    private const int ModeFatal = 1 << 4;
    private const int ModeAssetImportError = 1 << 6;
    private const int ModeAssetImportWarning = 1 << 7;
    private const int ModeScriptingError = 1 << 8;
    private const int ModeScriptingWarning = 1 << 9;
    private const int ModeScriptingLog = 1 << 10;
    private const int ModeScriptCompileError = 1 << 11;
    private const int ModeScriptCompileWarning = 1 << 12;
    private const int ModeScriptingException = 1 << 17;
    private const int ModeGraphCompileError = 1 << 20;
    private const int ModeScriptingAssertion = 1 << 21;

    [Fact]
    public void Console_WhenEmpty_ReturnsEmptyMessageAndPairsStartEnd()
    {
        using var scope = new UnityInspectTestScope();

        string result = Inspect.Console();

        Assert.Equal("(No entries in Unity Console)", result);
        Assert.Equal(1, LogEntries.StartGettingEntriesCallCount);
        Assert.Equal(1, LogEntries.EndGettingEntriesCallCount);
    }

    [Fact]
    public void Console_WhenSeverityNone_ReturnsShortCircuitMessageWithoutReadingEntries()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Hello", Mode = ModeScriptingLog });

        string result = Inspect.Console(severity: ConsoleSeverity.None);

        Assert.Equal("(No Console entries matched: severity is ConsoleSeverity.None)", result);
        Assert.Equal(0, LogEntries.StartGettingEntriesCallCount);
    }

    [Fact]
    public void Console_MapsAllUnityModeFlagsToThreeSeverityBuckets()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = "m_err", Mode = ModeError },
            new LogEntries.StubEntry { Message = "m_assert", Mode = ModeAssert },
            new LogEntries.StubEntry { Message = "m_fatal", Mode = ModeFatal },
            new LogEntries.StubEntry { Message = "m_import_err", Mode = ModeAssetImportError },
            new LogEntries.StubEntry { Message = "m_script_err", Mode = ModeScriptingError },
            new LogEntries.StubEntry { Message = "m_compile_err", Mode = ModeScriptCompileError },
            new LogEntries.StubEntry { Message = "m_exception", Mode = ModeScriptingException },
            new LogEntries.StubEntry { Message = "m_graph_err", Mode = ModeGraphCompileError },
            new LogEntries.StubEntry { Message = "m_script_assert", Mode = ModeScriptingAssertion },
            new LogEntries.StubEntry { Message = "m_import_warn", Mode = ModeAssetImportWarning },
            new LogEntries.StubEntry { Message = "m_script_warn", Mode = ModeScriptingWarning },
            new LogEntries.StubEntry { Message = "m_compile_warn", Mode = ModeScriptCompileWarning },
            new LogEntries.StubEntry { Message = "m_log", Mode = ModeLog },
            new LogEntries.StubEntry { Message = "m_script_log", Mode = ModeScriptingLog },
            new LogEntries.StubEntry { Message = "m_fallback", Mode = 0 }
        });

        string all = Inspect.Console();
        Assert.Contains("Console entries (15 shown, 15 unique matched of 15 total; 9 error, 3 warning, 3 log):", all);
        Assert.Contains("[Error] m_assert", all);
        Assert.Contains("[Error] m_exception", all);
        Assert.Contains("[Error] m_graph_err", all);
        Assert.Contains("[Error] m_script_assert", all);
        Assert.Contains("[Warning] m_compile_warn", all);
        Assert.Contains("[Log] m_fallback", all);

        string errorsAndWarnings = Inspect.Console(severity: ConsoleSeverity.Error | ConsoleSeverity.Warning);
        Assert.Contains("Console entries (12 shown, 12 unique matched of 15 total; 9 error, 3 warning, 3 log):", errorsAndWarnings);
        Assert.DoesNotContain("[Log]", errorsAndWarnings);
        Assert.Contains("[Error] m_exception", errorsAndWarnings);
        Assert.Contains("[Error] m_script_assert", errorsAndWarnings);
        Assert.Contains("[Warning] m_script_warn", errorsAndWarnings);
    }

    [Fact]
    public void Console_ScriptingAssertionMode_IsClassifiedAsErrorAndReturnedByErrorFilter()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = "Assertion failed", Mode = ModeScriptingAssertion },
            new LogEntries.StubEntry { Message = "Normal log", Mode = ModeScriptingLog },
            new LogEntries.StubEntry { Message = "Normal warning", Mode = ModeScriptingWarning }
        });

        string errorsOnly = Inspect.Console(ConsoleSeverity.Error);

        Assert.Contains("Console entries (1 shown, 1 unique matched of 3 total; 1 error, 1 warning, 1 log):", errorsOnly);
        Assert.Contains("[Error] Assertion failed", errorsOnly);
        Assert.DoesNotContain("Normal log", errorsOnly);
        Assert.DoesNotContain("Normal warning", errorsOnly);
    }

    [Fact]
    public void Console_AlwaysCollapsesDuplicatesAndPlacesCountPrefixFirstWithTimestamp()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry
            {
                Message = "[18:24:01.100] NullReferenceException: Object reference not set\nPlayer:Update () (at Assets/Scripts/Player.cs:42)",
                File = @"C:\Project\Assets\Scripts\Player.cs",
                Line = 42,
                Mode = ModeScriptingException,
                Count = 5
            },
            new LogEntries.StubEntry
            {
                Message = "[18:24:03.000] Low memory warning",
                File = "Assets/Scripts/Mem.cs",
                Line = 10,
                Mode = ModeScriptingWarning,
                Count = 1
            },
            new LogEntries.StubEntry
            {
                Message = "[18:24:05.812] NullReferenceException: Object reference not set\nPlayer:Update () (at Assets/Scripts/Player.cs:42)",
                File = "Assets/Scripts/Player.cs",
                Line = 42,
                Mode = ModeScriptingException,
                Count = 7
            },
            new LogEntries.StubEntry
            {
                Message = "Tick\nUnityEngine.Debug:Log (object)",
                Mode = ModeScriptingLog,
                Count = 2
            }
        });

        string result = Inspect.Console();

        Assert.Contains("Console entries (3 shown, 3 unique matched of 15 total; 12 error, 1 warning, 2 log):", result);
        Assert.Contains("(x12) [18:24:05.812] [Error] NullReferenceException: Object reference not set (Assets/Scripts/Player.cs:42)", result);
        Assert.Contains("[18:24:03.000] [Warning] Low memory warning (Assets/Scripts/Mem.cs:10)", result);
        Assert.DoesNotContain("(x1)", result);
        Assert.Contains("(x2) [Log] Tick", result);

        // Latest occurrence order: 18:24:03.000 warning precedes 18:24:05.812 recurring error
        int warnIdx = result.IndexOf("[18:24:03.000] [Warning]", StringComparison.Ordinal);
        int errIdx = result.IndexOf("(x12) [18:24:05.812] [Error]", StringComparison.Ordinal);
        Assert.True(warnIdx >= 0 && errIdx > warnIdx);
    }

    [Fact]
    public void Console_RecurringOldErrorMovesToLatestPositionAndSurvivesMaxItemsTailTruncation()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Recurring error", Mode = ModeScriptingError });
        for (int i = 1; i <= 5; i++)
        {
            LogEntries.Entries.Add(new LogEntries.StubEntry { Message = $"Noise {i}", Mode = ModeScriptingLog });
        }
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Recurring error", Mode = ModeScriptingError });

        string result = Inspect.Console(maxItems: 2);

        Assert.Contains("Console entries (2 shown, 6 unique matched of 7 total; 2 error, 0 warning, 5 log):", result);
        Assert.Contains("[Log] Noise 5", result);
        Assert.Contains("(x2) [Error] Recurring error", result);
        Assert.Contains(Inspect.ItemTruncationMarker, result);
    }

    [Fact]
    public void Console_WildcardFilterMatchesMultilineMessageAndMultilineStackTrace()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry
            {
                Message = "First line\nSecond target line\nUnityEngine.DebugLogHandler:Internal_Log ()\nUnityEngine.Debug:Assert (bool)\nMySystem:Verify () (at Assets/Scripts/MySystem.cs:77)\nMySystem:Tick () (at Assets/Scripts/MySystem.cs:99)",
                Mode = ModeAssert
            },
            new LogEntries.StubEntry
            {
                Message = "Unrelated log",
                Mode = ModeScriptingLog
            }
        });

        string byMultilineMessage = Inspect.Console(filter: "*Second target*");
        Assert.Contains("First line\\nSecond target line", byMultilineMessage);
        Assert.DoesNotContain("Unrelated log", byMultilineMessage);

        string byMultilineStack = Inspect.Console(filter: "*MySystem:Tick*", includeStackTrace: true);
        Assert.Contains("First line\\nSecond target line (Assets/Scripts/MySystem.cs:77)", byMultilineStack);
        Assert.DoesNotContain("UnityEngine.DebugLogHandler:", byMultilineStack);
        Assert.DoesNotContain("UnityEngine.Debug:Assert", byMultilineStack);
        Assert.Contains("  MySystem:Verify () (at Assets/Scripts/MySystem.cs:77)", byMultilineStack);
        Assert.Contains("  MySystem:Tick () (at Assets/Scripts/MySystem.cs:99)", byMultilineStack);
        Assert.DoesNotContain("Unrelated log", byMultilineStack);
    }

    [Fact]
    public void Console_FiltersBySubstringAndWildcardAcrossMessageStackAndFile()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry
            {
                Message = "Failed to load texture\nAssetLoader:Load () (at Assets/Scripts/AssetLoader.cs:88)",
                File = "Assets/Scripts/AssetLoader.cs",
                Line = 88,
                Mode = ModeScriptingError
            },
            new LogEntries.StubEntry
            {
                Message = "Player spawned",
                File = "Assets/Scripts/Spawner.cs",
                Line = 12,
                Mode = ModeScriptingLog
            }
        });

        string byWildcard = Inspect.Console(filter: "*texture*");
        Assert.Contains("Failed to load texture", byWildcard);
        Assert.DoesNotContain("Player spawned", byWildcard);

        string byFile = Inspect.Console(filter: "Spawner.cs");
        Assert.Contains("Player spawned", byFile);
        Assert.DoesNotContain("Failed to load texture", byFile);

        string byStack = Inspect.Console(filter: "AssetLoader:Load");
        Assert.Contains("Failed to load texture", byStack);
        Assert.DoesNotContain("Player spawned", byStack);

        string noMatch = Inspect.Console(filter: "DoesNotExist");
        Assert.Equal("(No Console entries matched; 2 total in Console: 1 error, 0 warning, 1 log)", noMatch);
    }

    [Fact]
    public void Console_IncludeStackTraceTogglesIndentedFramesAndStripsDebugLogPlumbing()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "Something happened\nUnityEngine.Debug:LogWarning (object)\nMySystem:Check () (at Assets/Scripts/MySystem.cs:25)\nMySystem:Update () (at Assets/Scripts/MySystem.cs:10)",
            File = string.Empty,
            Line = 0,
            Mode = ModeScriptingWarning
        });

        string compact = Inspect.Console(includeStackTrace: false);
        Assert.Contains("[Warning] Something happened (Assets/Scripts/MySystem.cs:25)", compact);
        Assert.DoesNotContain("MySystem:Update ()", compact);

        string detailed = Inspect.Console(includeStackTrace: true);
        Assert.Contains("[Warning] Something happened (Assets/Scripts/MySystem.cs:25)", detailed);
        Assert.DoesNotContain("UnityEngine.Debug:LogWarning", detailed);
        Assert.Contains("  MySystem:Check () (at Assets/Scripts/MySystem.cs:25)", detailed);
        Assert.Contains("  MySystem:Update () (at Assets/Scripts/MySystem.cs:10)", detailed);
    }

    [Fact]
    public void Console_FiltersOutInternalUnityLeanMcpHarnessLogs()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = "UnityLeanMcp: Server started", Mode = ModeScriptingLog },
            new LogEntries.StubEntry { Message = "[12:00:00] UnityLeanMcp: Refresh complete", Mode = ModeScriptingLog },
            new LogEntries.StubEntry { Message = "User log", Mode = ModeScriptingLog }
        });

        string result = Inspect.Console();

        Assert.Contains("Console entries (1 shown, 1 unique matched of 1 total; 0 error, 0 warning, 1 log):", result);
        Assert.Contains("[Log] User log", result);
        Assert.DoesNotContain("UnityLeanMcp:", result);
    }

    [Fact]
    public void Console_MaxItemsReturnsMostRecentTailInChronologicalOrderWithTruncationMarker()
    {
        using var scope = new UnityInspectTestScope();
        for (int i = 1; i <= 5; i++)
        {
            LogEntries.Entries.Add(new LogEntries.StubEntry
            {
                Message = $"Entry {i}",
                Mode = ModeScriptingLog
            });
        }

        string result = Inspect.Console(maxItems: 2);

        Assert.Contains("Console entries (2 shown, 5 unique matched of 5 total; 0 error, 0 warning, 5 log):", result);
        Assert.DoesNotContain("Entry 1", result);
        Assert.DoesNotContain("Entry 2", result);
        Assert.DoesNotContain("Entry 3", result);
        int headerIdx = result.IndexOf("Console entries (2 shown, 5 unique matched of 5 total; 0 error, 0 warning, 5 log):", StringComparison.Ordinal);
        int markerIdx = result.IndexOf(Inspect.ItemTruncationMarker, StringComparison.Ordinal);
        int idx4 = result.IndexOf("[Log] Entry 4", StringComparison.Ordinal);
        int idx5 = result.IndexOf("[Log] Entry 5", StringComparison.Ordinal);
        Assert.True(headerIdx >= 0);
        Assert.True(markerIdx > headerIdx, "Truncation marker should appear after the header.");
        Assert.True(idx4 > markerIdx, "Truncation marker should appear at the top before the first shown entry.");
        Assert.True(idx5 > idx4);
    }

    [Fact]
    public void Console_DoesNotDuplicateInlineFileLocationForCompilerErrors()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "Assets/Scripts/Broken.cs(12,5): error CS1002: ; expected",
            File = "Assets/Scripts/Broken.cs",
            Line = 12,
            Mode = ModeScriptCompileError
        });

        string result = Inspect.Console();

        Assert.Contains("[Error] Assets/Scripts/Broken.cs(12,5): error CS1002: ; expected", result);
        Assert.DoesNotContain("(Assets/Scripts/Broken.cs:12)", result);
    }

    [Fact]
    public void Console_WhenGetEntryThrows_StillCallsEndGettingEntries()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Boom", Mode = ModeError });
        LogEntries.ThrowOnGetEntry = true;

        string result = Inspect.Console();

        Assert.StartsWith("(Unity Console inspection failed:", result);
        Assert.Equal(1, LogEntries.StartGettingEntriesCallCount);
        Assert.Equal(1, LogEntries.EndGettingEntriesCallCount);
    }

    [Fact]
    public void Console_WhenUiFiltersHideEntries_IncludesConciseNoteInHeader()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Visible log", Mode = ModeScriptingLog });
        LogEntries.UnfilteredErrorCount = 2;
        LogEntries.UnfilteredWarningCount = 1;
        LogEntries.UnfilteredLogCount = 1;

        string result = Inspect.Console();

        Assert.Contains(
            "Console entries (1 shown, 1 unique matched of 1 total; 0 error, 0 warning, 1 log) [Console UI filters hiding 3: 2 error, 1 warning, 0 log]:",
            result);
        Assert.Contains("[Log] Visible log", result);
    }

    [Fact]
    public void Console_WhenUiSearchFilterHidesEntries_IncludesSearchTextInHeaderNote()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Player spawned", Mode = ModeScriptingLog });
        LogEntries.UnfilteredErrorCount = 1;
        LogEntries.UnfilteredWarningCount = 0;
        LogEntries.UnfilteredLogCount = 3;
        LogEntries.FilteringText = "Player";

        string result = Inspect.Console();

        Assert.Contains(
            "Console entries (1 shown, 1 unique matched of 1 total; 0 error, 0 warning, 1 log) [Console UI filters hiding 3: 1 error, 0 warning, 2 log; search: \"Player\"]:",
            result);
    }

    [Fact]
    public void Console_WhenUiFiltersHideAllEntries_DoesNotReportEmptyConsole()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.UnfilteredErrorCount = 3;
        LogEntries.UnfilteredWarningCount = 1;
        LogEntries.UnfilteredLogCount = 0;
        LogEntries.FilteringText = "Missing";

        string result = Inspect.Console();

        Assert.Equal(
            "(No visible entries in Unity Console; Console UI filters hiding 4: 3 error, 1 warning, 0 log; search: \"Missing\")",
            result);
    }

    [Fact]
    public void Console_WhenNoEntriesMatchQueryAndUiFiltersHideEntries_IncludesFilterNote()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Visible log", Mode = ModeScriptingLog });
        LogEntries.UnfilteredErrorCount = 2;
        LogEntries.UnfilteredWarningCount = 0;
        LogEntries.UnfilteredLogCount = 1;

        string result = Inspect.Console(filter: "DoesNotExist");

        Assert.Equal(
            "(No Console entries matched; 1 total in Console: 0 error, 0 warning, 1 log; Console UI filters hiding 2: 2 error, 0 warning, 0 log)",
            result);
    }

    [Fact]
    public void Console_WhenUiSearchTextMatchesAllEntries_DoesNotEmitHiddenNote()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Player spawned", Mode = ModeScriptingLog });
        LogEntries.FilteringText = "Player";

        string result = Inspect.Console();

        Assert.Contains("Console entries (1 shown, 1 unique matched of 1 total; 0 error, 0 warning, 1 log):", result);
        Assert.DoesNotContain("Console UI filters hiding", result);
    }

    [Fact]
    public void Console_InternalHarnessLogsDoNotTriggerFalseHiddenFilterNote()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = "UnityLeanMcp: Server started", Mode = ModeScriptingLog, Count = 2 },
            new LogEntries.StubEntry { Message = "User log", Mode = ModeScriptingLog }
        });

        string result = Inspect.Console();

        Assert.Contains("Console entries (1 shown, 1 unique matched of 1 total; 0 error, 0 warning, 1 log):", result);
        Assert.DoesNotContain("Console UI filters hiding", result);
    }

    [Fact]
    public void Console_UsesCompiledDelegatesForLogEntriesApi()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry { Message = "Hello", Mode = ModeScriptingLog });

        string result = Inspect.Console();

        Assert.Contains("[Log] Hello", result);
        Assert.True(Inspect.AreLogEntriesDelegatesCompiledForTesting());
    }

    [Fact]
    public void Console_SeverityFilteringCountsInternalLogsAcrossFilteredOutSeverities()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = "UnityLeanMcp: Internal error", Mode = ModeScriptingError },
            new LogEntries.StubEntry { Message = "[12:00:00] UnityLeanMcp: Internal warning", Mode = ModeScriptingWarning, Count = 2 },
            new LogEntries.StubEntry { Message = "UnityLeanMcp: Internal log", Mode = ModeScriptingLog, Count = 3 },
            new LogEntries.StubEntry { Message = "User error", Mode = ModeScriptingError },
            new LogEntries.StubEntry { Message = "User warning", Mode = ModeScriptingWarning },
            new LogEntries.StubEntry { Message = "User log", Mode = ModeScriptingLog }
        });

        string result = Inspect.Console(severity: ConsoleSeverity.Error);

        Assert.Contains("Console entries (1 shown, 1 unique matched of 3 total; 1 error, 1 warning, 1 log):", result);
        Assert.Contains("[Error] User error", result);
        Assert.DoesNotContain("UnityLeanMcp:", result);
        Assert.DoesNotContain("User warning", result);
        Assert.DoesNotContain("User log", result);
        Assert.DoesNotContain("Console UI filters hiding", result);
    }

    [Fact]
    public void Console_SeverityFilteringHandlesLargeEntryCountsCleanly()
    {
        using var scope = new UnityInspectTestScope();
        for (int i = 0; i < 20000; i++)
        {
            LogEntries.Entries.Add(new LogEntries.StubEntry
            {
                Message = $"[12:00:00.000] Noise log {i}\nUnityEngine.Debug:Log (object)\nNoiseSystem:Tick () (at Assets/Scripts/Noise.cs:10)",
                File = "Assets/Scripts/Noise.cs",
                Line = 10,
                Mode = ModeScriptingLog
            });
        }

        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "Critical failure A\nGame:Run () (at Assets/Scripts/Game.cs:42)",
            File = "Assets/Scripts/Game.cs",
            Line = 42,
            Mode = ModeScriptingError
        });
        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "Critical failure B\nGame:Run () (at Assets/Scripts/Game.cs:84)",
            File = "Assets/Scripts/Game.cs",
            Line = 84,
            Mode = ModeScriptingException
        });

        string result = Inspect.Console(severity: ConsoleSeverity.Error);

        Assert.Contains("Console entries (2 shown, 2 unique matched of 20002 total; 2 error, 0 warning, 20000 log):", result);
        Assert.Contains("[Error] Critical failure A (Assets/Scripts/Game.cs:42)", result);
        Assert.Contains("[Error] Critical failure B (Assets/Scripts/Game.cs:84)", result);
        Assert.DoesNotContain("Noise log", result);
    }

    [Fact]
    public void LooksLikeStackTraceLine_RequiresParenthesisForAtPrefix()
    {
        Assert.False(Inspect.LooksLikeStackTraceLine("at the start of frame"));
        Assert.False(Inspect.LooksLikeStackTraceLine("  at runtime without parens"));
        Assert.True(Inspect.LooksLikeStackTraceLine("  at MyNamespace.MyType.Tick() in Assets/Scripts/MyType.cs:line 12"));
        Assert.True(Inspect.LooksLikeStackTraceLine("at MyType.Run () [0x00000] in <filename unknown>:0"));
    }

    [Fact]
    public void Console_MultilineProseStartingWithAt_IsNotSplitIntoStackTrace()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "Physics warning\nat the start of frame\nMySystem:Tick () (at Assets/Scripts/MySystem.cs:20)",
            File = "Assets/Scripts/MySystem.cs",
            Line = 20,
            Mode = ModeScriptingWarning
        });

        string compact = Inspect.Console(includeStackTrace: false);
        Assert.Contains("Physics warning\\nat the start of frame", compact);

        string detailed = Inspect.Console(includeStackTrace: true);
        Assert.Contains("Physics warning\\nat the start of frame", detailed);
        Assert.Contains("  MySystem:Tick () (at Assets/Scripts/MySystem.cs:20)", detailed);
    }

    [Fact]
    public void BuildConsoleFilterRegex_UsesCultureInvariantAndMatchTimeout()
    {
        var regex = Inspect.BuildConsoleFilterRegex("*texture*");
        Assert.NotNull(regex);
        Assert.True(regex.Options.HasFlag(System.Text.RegularExpressions.RegexOptions.CultureInvariant));
        Assert.True(regex.Options.HasFlag(System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.True(regex.Options.HasFlag(System.Text.RegularExpressions.RegexOptions.Singleline));
        Assert.Equal(Inspect.DefaultWildcardRegexTimeout, regex.MatchTimeout);
        Assert.Null(Inspect.BuildConsoleFilterRegex("plainSubstring"));
    }

    [Fact]
    public void Console_FastPathDuplicatesWithVaryingTimestamps_PreservesLastTimestampAndMoveToEndOrder()
    {
        using var scope = new UnityInspectTestScope();
        const string body = "Repeated tick failure\nUnityEngine.Debug:LogError (object)\nLoop:Tick () (at Assets/Scripts/Loop.cs:15)";
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = $"[10:00:01.100] {body}", Mode = ModeScriptingError },
            new LogEntries.StubEntry { Message = "[10:00:02.000] Intervening warning", Mode = ModeScriptingWarning },
            new LogEntries.StubEntry { Message = $"[10:00:03.250] {body}", Mode = ModeScriptingError },
            new LogEntries.StubEntry { Message = $"[10:00:04.999] {body}", Mode = ModeScriptingError }
        });

        string result = Inspect.Console();

        Assert.Contains("Console entries (2 shown, 2 unique matched of 4 total; 3 error, 1 warning, 0 log):", result);
        Assert.Contains("(x3) [10:00:04.999] [Error] Repeated tick failure (Assets/Scripts/Loop.cs:15)", result);
        int warnIdx = result.IndexOf("[10:00:02.000] [Warning] Intervening warning", StringComparison.Ordinal);
        int errIdx = result.IndexOf("(x3) [10:00:04.999] [Error] Repeated tick failure", StringComparison.Ordinal);
        Assert.True(warnIdx >= 0 && errIdx > warnIdx);
    }

    [Fact]
    public void Console_FastPathDuplicatesMixedTimestampAndUntimestamped_CollapsesAndRetainsNonEmptyTimestamp()
    {
        using var scope = new UnityInspectTestScope();
        const string body = "Shared message\nSystem:Run () (at Assets/Scripts/System.cs:8)";
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry { Message = $"[12:34:56.789] {body}", Mode = ModeScriptingWarning },
            new LogEntries.StubEntry { Message = "Other log", Mode = ModeScriptingLog },
            new LogEntries.StubEntry { Message = body, Mode = ModeScriptingWarning },
            new LogEntries.StubEntry { Message = body, Mode = ModeScriptingWarning }
        });

        string result = Inspect.Console();

        Assert.Contains("Console entries (2 shown, 2 unique matched of 4 total; 0 error, 3 warning, 1 log):", result);
        Assert.Contains("(x3) [12:34:56.789] [Warning] Shared message (Assets/Scripts/System.cs:8)", result);
        int logIdx = result.IndexOf("[Log] Other log", StringComparison.Ordinal);
        int warnIdx = result.IndexOf("(x3) [12:34:56.789] [Warning] Shared message", StringComparison.Ordinal);
        Assert.True(logIdx >= 0 && warnIdx > logIdx);
    }

    [Fact]
    public void Console_FastPathDuplicatesWithDifferentRawPathsAndLineEndings_CollapseIntoSameEntry()
    {
        using var scope = new UnityInspectTestScope();
        LogEntries.Entries.AddRange(new[]
        {
            new LogEntries.StubEntry
            {
                Message = "[08:00:01] Same issue\r\nWorker:Step () (at Assets/Scripts/Worker.cs:30)",
                File = @"C:\Repo\Assets\Scripts\Worker.cs",
                Line = 30,
                Mode = ModeScriptingError
            },
            new LogEntries.StubEntry
            {
                Message = "[08:00:02] Same issue\nWorker:Step () (at Assets/Scripts/Worker.cs:30)",
                File = "Assets/Scripts/Worker.cs",
                Line = 30,
                Mode = ModeScriptingError
            },
            new LogEntries.StubEntry
            {
                Message = "[08:00:03] Same issue\r\nWorker:Step () (at Assets/Scripts/Worker.cs:30)",
                File = @"C:\Repo\Assets\Scripts\Worker.cs",
                Line = 30,
                Mode = ModeScriptingError
            }
        });

        string result = Inspect.Console();

        Assert.Contains("Console entries (1 shown, 1 unique matched of 3 total; 3 error, 0 warning, 0 log):", result);
        Assert.Contains("(x3) [08:00:03] [Error] Same issue (Assets/Scripts/Worker.cs:30)", result);
    }

    [Fact]
    public void Console_FastPathFilteredOutDuplicatesAndBracketNonTimestamps_PreserveTotalsAndTags()
    {
        using var scope = new UnityInspectTestScope();
        for (int i = 0; i < 100; i++)
        {
            LogEntries.Entries.Add(new LogEntries.StubEntry
            {
                Message = "[NoiseTag] Repeated background tick\nBg:Tick () (at Assets/Scripts/Bg.cs:5)",
                Mode = ModeScriptingLog
            });
        }

        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "[Subsystem] Important event",
            Mode = ModeScriptingWarning
        });
        LogEntries.Entries.Add(new LogEntries.StubEntry
        {
            Message = "[Subsystem] Important event",
            Mode = ModeScriptingWarning
        });

        string result = Inspect.Console(filter: "*Important*");

        Assert.Contains("Console entries (1 shown, 1 unique matched of 102 total; 0 error, 2 warning, 100 log):", result);
        Assert.Contains("(x2) [Warning] [Subsystem] Important event", result);
        Assert.DoesNotContain("[NoiseTag]", result);
    }

    [Fact]
    public void TruncateSingleLine_RespectsSurrogatePairsAndCustomLineEndingReplacements()
    {
        // "ab😀c" has length 5 (high surrogate at index 2, low surrogate at index 3).
        Assert.Equal("ab...", Inspect.TruncateSingleLine("ab😀c", 3));
        Assert.Equal("ab😀...", Inspect.TruncateSingleLine("ab😀c", 4));
        Assert.Equal("ab😀c", Inspect.TruncateSingleLine("ab😀c", 5));
        Assert.Equal("line1\\nline2", Inspect.TruncateSingleLine("line1\r\nline2", 40));
        Assert.Equal("line1  line2", Inspect.TruncateSingleLine("line1\r\nline2", 40, newlineReplacement: " ", crReplacement: " "));
        Assert.Equal(string.Empty, Inspect.TruncateSingleLine(null, 10));
        Assert.Equal(string.Empty, Inspect.TruncateSingleLine(string.Empty, 10));
        Assert.Equal("...", Inspect.TruncateSingleLine("abc", 0));
    }
}
