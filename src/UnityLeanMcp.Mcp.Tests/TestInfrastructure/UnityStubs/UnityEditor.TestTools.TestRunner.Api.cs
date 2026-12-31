using System;
using System.Collections.Generic;

namespace UnityEditor.TestTools.TestRunner.Api
{
    public enum TestMode
    {
        EditMode = 1,
        PlayMode = 2
    }

    public enum TestStatus
    {
        Inconclusive,
        Skipped,
        Passed,
        Failed
    }

    public class Filter
    {
        public TestMode testMode;
        public string[]? testNames;
        public string[]? groupNames;
        public string[]? categoryNames;
        public string[]? assemblyNames;
    }

    public class ExecutionSettings
    {
        public Filter[] filters;
        public ExecutionSettings(params Filter[] filters) { this.filters = filters; }
    }

    public interface ITestAdaptor
    {
        string Name { get; }
        string FullName { get; }
        int TestCaseCount { get; }
        bool HasChildren { get; }
    }

    public interface ITestResultAdaptor
    {
        ITestAdaptor? Test { get; }
        string Name { get; }
        string FullName { get; }
        string ResultState { get; }
        TestStatus TestStatus { get; }
        double Duration { get; }
        string Message { get; }
        string StackTrace { get; }
        string Output { get; }
        int FailCount { get; }
        int PassCount { get; }
        int SkipCount { get; }
        bool HasChildren { get; }
        IEnumerable<ITestResultAdaptor>? Children { get; }
    }

    public interface ICallbacks
    {
        void RunStarted(ITestAdaptor testsToRun);
        void RunFinished(ITestResultAdaptor result);
        void TestStarted(ITestAdaptor test);
        void TestFinished(ITestResultAdaptor result);
    }

    public interface IErrorCallbacks : ICallbacks
    {
        void OnError(string message);
    }

    public class TestRunnerApi : UnityEngine.ScriptableObject
    {
        public static bool ActiveStateKnown = true;
        public static bool Active = false;
        public static Action<ExecutionSettings>? OnExecute;
        public static Func<ExecutionSettings, string>? OnExecuteWithGuid;
        public static Action<string>? OnCancelTestRun;
        public static ICallbacks? LastRegisteredCallbacks;

        public void RegisterCallbacks<T>(T callbacks) where T : ICallbacks
        {
            LastRegisteredCallbacks = callbacks;
        }
        public string Execute(ExecutionSettings settings)
        {
            if (OnExecuteWithGuid != null)
                return OnExecuteWithGuid(settings);

            OnExecute?.Invoke(settings);
            return Guid.NewGuid().ToString("N");
        }
        public static void CancelTestRun(string guid) => OnCancelTestRun?.Invoke(guid);
        internal static object? IsRunActive() => ActiveStateKnown ? (object)Active : null;
    }
}
