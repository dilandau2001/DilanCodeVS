using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.Composition.Hosting;
using System.ComponentModel.Composition.Primitives;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS
{
    /// <summary>
    /// Runs and debugs tests in Test Explorer, so the user sees them run there, and reads their results. Test
    /// Explorer's service is not public: it is reached by its MEF contract and called by reflection. When it is
    /// missing or has changed, <see cref="TryCreate"/> returns null and the tests run with dotnet test instead.
    /// </summary>
    internal sealed class TestExplorerBridge
    {
        private const string Contract = "Microsoft.VisualStudio.TestWindow.Extensibility.ITestsService";
        private const string OperationContract = "Microsoft.VisualStudio.TestWindow.Extensibility.IOperationState";
        private const string VsTestContract = "Microsoft.VisualStudio.TestWindow.Extensibility.IVsTestService";
        private readonly object _service;
        private readonly Type _type;
        /// <summary>
        /// The service under ITestsService: it runs the tests that match a query (by full name). ITestsService.RunTestsAsync
        /// looks the ids up as test case ids, which are not the ids its tests have ("No tests found to run"). May be null.
        /// </summary>
        private object _vsTests;
        private Type _vsTestsType;
        /// <summary>Test Explorer's operation state: it says when a test run starts and finishes. May be null.</summary>
        private readonly object _operations;

        private TestExplorerBridge(object service, Type type, object operations)
        {
            _service = service;
            _type = type;
            _operations = operations;
        }

        /// <summary>A test as Test Explorer knows it.</summary>
        internal sealed class TestItem
        {
            private readonly object _test;
            private readonly Type _type;

            public TestItem(object test, Type type)
            {
                _test = test;
                _type = type;
            }

            private object Get(string name)
            {
                try { return _type.GetProperty(name)?.GetValue(_test); }
                catch (TargetInvocationException) { return null; }
            }

            public Guid Id => Get("Id") is Guid id ? id : Guid.Empty;
            public string FullyQualifiedName => Get("FullyQualifiedName") as string ?? "";
            public string DisplayName => Get("DisplayName") as string ?? FullyQualifiedName;
            /// <summary>None, Failed, Skipped, Passed, NotFound or NotRun.</summary>
            public string State => Get("State")?.ToString() ?? "None";
            public bool IsRunning => Get("IsCurrentlyRunning") is bool running && running;
            public string Source => Get("Source") as string ?? "";
            public string FilePath => Get("FilePath") as string;
            public int LineNumber => Get("LineNumber") is int line ? line : 0;

            /// <summary>The latest result: order received, message, stack trace and output.</summary>
            public (long Order, string Message, string StackTrace, string Output) LastResult()
            {
                if (!(Get("Results") is IEnumerable results)) return (-1, null, null, null);
                object last = null;
                long order = -1;
                foreach (var result in results)
                {
                    var type = result.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "IResult") ?? result.GetType();
                    var received = type.GetProperty("ReceivedOrder")?.GetValue(result) is long value ? value : 0;
                    if (last != null && received < order) continue;
                    last = result;
                    order = received;
                }
                if (last == null) return (-1, null, null, null);
                var resultType = last.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "IResult") ?? last.GetType();
                string Text(string name) => resultType.GetProperty(name)?.GetValue(last) as string;
                return (order, Text("ErrorMessage"), Text("ErrorStackTrace"), Text("StandardOutput"));
            }
        }

        public static TestExplorerBridge TryCreate()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var components = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
                object Export(string contract)
                {
                    var import = new ContractBasedImportDefinition(contract, contract, null, ImportCardinality.ZeroOrMore, false, false,
                        System.ComponentModel.Composition.CreationPolicy.Any);
                    try { return components?.DefaultExportProvider.GetExports(import).FirstOrDefault()?.Value; }
                    catch (Exception) { return null; }
                }
                var service = Export(Contract);
                var type = service?.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == Contract);
                if (type == null || type.GetMethod("RunTestsAsync") == null || type.GetMethod("GetTestsAsEnumerableAsync", Type.EmptyTypes) == null) return null;
                var bridge = new TestExplorerBridge(service, type, Export(OperationContract));
                var vsTests = Export(VsTestContract);
                bridge._vsTestsType = vsTests?.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == VsTestContract);
                if (bridge._vsTestsType != null) bridge._vsTests = vsTests;
                return bridge;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The tests of the solution, or only those with the ids. Asking for them is slow (Test Explorer writes a
        /// warning to its output each time): it is done to find the tests to run and to read their results.
        /// (GetTestsAsEnumerableAsync(ids) looks the ids up as test case ids too, and finds nothing.)
        /// </summary>
        public async Task<List<TestItem>> TestsAsync(ICollection<Guid> ids = null)
        {
            var task = (Task)_type.GetMethod("GetTestsAsEnumerableAsync", Type.EmptyTypes).Invoke(_service, null);
            await task.ConfigureAwait(false);
            var tests = task.GetType().GetProperty("Result")?.GetValue(task) as IEnumerable;
            var result = new List<TestItem>();
            if (tests == null) return result;
            foreach (var test in tests)
            {
                var type = test.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "ITest" && i.Namespace == _type.Namespace) ?? test.GetType();
                var item = new TestItem(test, type);
                if (ids == null || ids.Contains(item.Id)) result.Add(item);
            }
            return result;
        }

        private Task<bool> InvokeAsync(string method, IReadOnlyCollection<TestItem> tests)
        {
            var query = _vsTests == null ? null : RecordIdQuery(tests.Select(t => t.Id.ToString()).Distinct().ToList());
            if (query != null)
            {
                var byQuery = _vsTestsType.GetMethod(method, new[] { query.GetType(), typeof(CancellationToken) });
                if (byQuery != null)
                {
                    RunVia = "IVsTestService by TestCaseRecordId";
                    return (Task<bool>)byQuery.Invoke(_vsTests, new[] { query, CancellationToken.None });
                }
            }
            RunVia = _vsTests == null ? "ITestsService by id; IVsTestService not found"
                : "ITestsService by id; " + (query == null ? "no TestQuery: " + _queryProblem : "IVsTestService has no " + method + "(TestQuery)");
            return (Task<bool>)_type.GetMethod(method, new[] { typeof(IEnumerable<Guid>) }).Invoke(_service, new object[] { tests.Select(t => t.Id).ToList() });
        }

        /// <summary>
        /// A TestQuery for the tests with these ids. ITest.Id is the test case record id; the query is the one Visual
        /// Studio's Copilot uses to debug a test (TestPropertyType.TestCaseRecordId, FilterMatchKind.Contains).
        /// </summary>
        private string _queryProblem;

        private object RecordIdQuery(List<string> ids)
        {
            try
            {
                var assembly = _vsTestsType.Assembly;
                var queryType = assembly.GetType("Microsoft.VisualStudio.TestWindow.Extensibility.TestQuery");
                var propertyType = assembly.GetType("Microsoft.VisualStudio.TestWindow.Extensibility.TestPropertyType");
                var matchType = assembly.GetType("Microsoft.VisualStudio.TestWindow.Extensibility.FilterMatchKind");
                if (queryType == null || propertyType == null || matchType == null)
                {
                    _queryProblem = "types not found in " + assembly.GetName().Name;
                    return null;
                }
                // The constructor is internal.
                var constructor = queryType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new[] { propertyType, typeof(IEnumerable<string>), matchType }, null);
                if (constructor == null) _queryProblem = "no constructor";
                return constructor?.Invoke(new[] { Enum.Parse(propertyType, "TestCaseRecordId"), ids, Enum.Parse(matchType, "Contains") });
            }
            catch (Exception e)
            {
                _queryProblem = (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message;
                return null;
            }
        }

        /// <summary>How the last run was asked for, for diagnostics.</summary>
        public string RunVia { get; private set; } = "";

        public Task<bool> RunAsync(IReadOnlyCollection<TestItem> tests) => InvokeAsync("RunTestsAsync", tests);

        public Task<bool> DebugAsync(IReadOnlyCollection<TestItem> tests) => InvokeAsync("DebugTestsAsync", tests);

        /// <summary>The tests whose full name contains any of the names (all if there are none) and, with a project, from its assembly.</summary>
        public static List<TestItem> Select(IEnumerable<TestItem> tests, IReadOnlyCollection<string> names, string projectName) =>
            tests.Where(t => names.Count == 0 || names.Any(n => t.FullyQualifiedName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0
                                                              || t.DisplayName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                 .Where(t => string.IsNullOrEmpty(projectName)
                             || System.IO.Path.GetFileNameWithoutExtension(t.Source).Equals(projectName, StringComparison.OrdinalIgnoreCase)
                             || (t.FilePath ?? "").IndexOf("\\" + projectName + "\\", StringComparison.OrdinalIgnoreCase) >= 0)
                 .ToList();

        /// <summary>
        /// Runs the tests in Test Explorer and waits until all of them have a new result, or nothing runs any more.
        /// Returns the report in the same shape as dotnet test's: total, passed, failed, skipped, failures.
        /// </summary>
        public async Task<JObject> RunAndWaitAsync(List<TestItem> tests, Func<Task<bool>> buildFailed, CancellationToken ct)
        {
            var before = tests.ToDictionary(t => t.Id, t => t.LastResult().Order);
            var ids = new HashSet<Guid>(before.Keys);
            var started = DateTime.UtcNow;
            using (var watch = OperationWatch.TryStart(_operations))
            {
                var run = RunAsync(tests);
                if (watch != null)
                {
                    // Test Explorer says when the run finishes: wait for that (or for the build to fail).
                    while (true)
                    {
#pragma warning disable VSTHRD003 // Completed by Test Explorer's operation event: nothing runs on it.
                        var finished = await Task.WhenAny(watch.Finished, Task.Delay(2000, ct)).ConfigureAwait(false) == watch.Finished;
#pragma warning restore VSTHRD003
                        ct.ThrowIfCancellationRequested();
                        if (finished) break;
                        // An operation ended without running tests: the build may have failed.
                        if (watch.TakeEndedWithoutRun())
                        {
                            if (await buildFailed().ConfigureAwait(false)) return null;
                            // Built but ran nothing ("No tests found to run"): do not wait for a run that will not come.
                            if (run.IsCompleted)
                            {
                                await Task.Delay(3000, ct).ConfigureAwait(false);
                                if (!watch.ExecutionStarted) break;
                            }
                        }
                        if (run.IsCompleted && !watch.ExecutionStarted && DateTime.UtcNow - started > TimeSpan.FromSeconds(20))
                        {
                            if (await buildFailed().ConfigureAwait(false)) return null;
                            if (DateTime.UtcNow - started > TimeSpan.FromMinutes(3)) break;
                        }
                        if (DateTime.UtcNow - started > TimeSpan.FromMinutes(60)) break;
                    }
                }
                else
                {
                    // Without the operation state: look at the tests now and then.
                    var sawRunning = false;
                    var idleSince = DateTime.UtcNow;
                    while (true)
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        var current = await TestsAsync(ids).ConfigureAwait(false);
                        if (current.Count > 0) tests = current;
                        var running = tests.Any(t => t.IsRunning);
                        if (running) { sawRunning = true; idleSince = DateTime.UtcNow; }
                        var updated = tests.Count(t => before.TryGetValue(t.Id, out var order) && t.LastResult().Order > order);
                        if (run.IsCompleted && !running)
                        {
                            if (updated == tests.Count) break;
                            if (sawRunning && DateTime.UtcNow - idleSince > TimeSpan.FromSeconds(4)) break;
                            if (!sawRunning && DateTime.UtcNow - started > TimeSpan.FromSeconds(20) && await buildFailed().ConfigureAwait(false)) return null;
                            if (!sawRunning && DateTime.UtcNow - started > TimeSpan.FromMinutes(3)) break;
                        }
                        if (DateTime.UtcNow - started > TimeSpan.FromMinutes(60)) break;
                    }
                }
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
            var final = await TestsAsync(ids).ConfigureAwait(false);
            if (final.Count > 0) tests = final;

            var failures = new JArray();
            int passed = 0, failed = 0, skipped = 0, notRun = 0;
            foreach (var test in tests)
            {
                var fresh = before.TryGetValue(test.Id, out var previous) && test.LastResult().Order > previous;
                var state = fresh ? test.State : "NotRun";
                switch (state)
                {
                    case "Passed": passed++; break;
                    case "Failed":
                        failed++;
                        if (failures.Count < 30)
                        {
                            var result = test.LastResult();
                            failures.Add(new JObject
                            {
                                ["test"] = test.FullyQualifiedName,
                                ["message"] = Cut(result.Message, 2000),
                                ["stackTrace"] = Cut(result.StackTrace, 3000),
                                ["output"] = Cut(result.Output, 1500),
                            });
                        }
                        break;
                    case "Skipped": skipped++; break;
                    default: notRun++; break;
                }
            }
            var report = new JObject
            {
                ["ranIn"] = "Test Explorer",
                ["total"] = tests.Count,
                ["passed"] = passed,
                ["failed"] = failed,
                ["skipped"] = skipped,
                ["failures"] = failures,
            };
            if (notRun > 0) report["notRun"] = notRun;
            return report;
        }

        /// <summary>Listens to Test Explorer's StateChanged event (by reflection) until the test run finishes.</summary>
        private sealed class OperationWatch : IDisposable
        {
            private readonly object _source;
            private readonly EventInfo _event;
            private readonly Delegate _handler;
            private readonly TaskCompletionSource<bool> _finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool _executionStarted;
            private int _endedWithoutRun;

            /// <summary>Whether an operation (build, discovery) ended without running tests since the last call.</summary>
            public bool TakeEndedWithoutRun() => Interlocked.Exchange(ref _endedWithoutRun, 0) == 1;

            public Task Finished => _finished.Task;
            /// <summary>Tests started to run (so the build worked).</summary>
            public bool ExecutionStarted => _executionStarted;

            private OperationWatch(object source, EventInfo info)
            {
                _source = source;
                _event = info;
                var argsType = info.EventHandlerType.GetGenericArguments().FirstOrDefault() ?? typeof(EventArgs);
                var method = typeof(OperationWatch).GetMethod(nameof(OnChanged), BindingFlags.NonPublic | BindingFlags.Instance).MakeGenericMethod(argsType);
                _handler = Delegate.CreateDelegate(info.EventHandlerType, this, method);
                info.AddEventHandler(source, _handler);
            }

            public static OperationWatch TryStart(object operations)
            {
                if (operations == null) return null;
                try
                {
                    var info = operations.GetType().GetInterfaces().Where(i => i.FullName == OperationContract)
                        .Select(i => i.GetEvent("StateChanged")).FirstOrDefault(e => e != null);
                    return info == null ? null : new OperationWatch(operations, info);
                }
                catch (Exception) { return null; }
            }

            private void OnChanged<T>(object sender, T args)
            {
                var state = args?.GetType().GetProperty("State")?.GetValue(args)?.ToString() ?? "";
                if (state.Contains("TestExecutionStarted") || state.Contains("TestExecutionStarting")) _executionStarted = true;
                else if (state.Contains("TestExecutionFinished") || state.Contains("TestExecutionCancelAndFinished"))
                {
                    _executionStarted = true;
                    _finished.TrySetResult(true);
                }
                // An operation (build, discovery...) ended without running tests: maybe the build failed.
                else if (state.Contains("OperationSetFinished") && !_executionStarted) Interlocked.Exchange(ref _endedWithoutRun, 1);
            }

            public void Dispose()
            {
                try { _event.RemoveEventHandler(_source, _handler); }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// Whether Test Explorer is running tests now (the user's runs too), from its StateChanged event, for waitFor and the
        /// state of the IDE. Null when Test Explorer does not publish it.
        /// </summary>
        internal static TestActivity WatchActivity()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var bridge = TryCreate();
            if (bridge?._operations == null) return null;
            try
            {
                var info = bridge._operations.GetType().GetInterfaces().Where(i => i.FullName == OperationContract)
                    .Select(i => i.GetEvent("StateChanged")).FirstOrDefault(e => e != null);
                return info == null ? null : new TestActivity(bridge._operations, info);
            }
            catch (Exception) { return null; }
        }

        internal sealed class TestActivity
        {
            // Kept: the event holds the handler, the handler this object.
            private readonly object _source;
            private volatile bool _running;

            public bool Running => _running;
            /// <summary>When the last test run ended (local time).</summary>
            public DateTime? LastEnded { get; private set; }
            public DateTime? LastStarted { get; private set; }

            internal TestActivity(object source, EventInfo info)
            {
                _source = source;
                var argsType = info.EventHandlerType.GetGenericArguments().FirstOrDefault() ?? typeof(EventArgs);
                var method = typeof(TestActivity).GetMethod(nameof(OnChanged), BindingFlags.NonPublic | BindingFlags.Instance).MakeGenericMethod(argsType);
                info.AddEventHandler(source, Delegate.CreateDelegate(info.EventHandlerType, this, method));
            }

            private void OnChanged<T>(object sender, T args)
            {
                var state = args?.GetType().GetProperty("State")?.GetValue(args)?.ToString() ?? "";
                if (state.Contains("TestExecutionStarting") || state.Contains("TestExecutionStarted"))
                {
                    if (!_running) LastStarted = DateTime.Now;
                    _running = true;
                }
                else if (state.Contains("TestExecutionFinished") || state.Contains("TestExecutionCancelAndFinished")
                         || (_running && (state.Contains("OperationSetFinished") || state.Contains("Canceled"))))
                {
                    if (_running) LastEnded = DateTime.Now;
                    _running = false;
                }
            }
        }

        private static string Cut(string text, int max) =>
            string.IsNullOrEmpty(text) ? null : text.Length > max ? text.Substring(0, max) + "\u2026" : text;
    }
}
