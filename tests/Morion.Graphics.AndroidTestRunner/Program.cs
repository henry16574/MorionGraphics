using System.Diagnostics;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Tests;

namespace Morion.Graphics.AndroidTestRunner;

/// <summary>
/// 輕量級 MSTest 反射執行器（零 <c>System.Security.Cryptography</c> 呼叫），
/// 專供 Android <c>linux-bionic-*</c> 宿主執行 <c>Morion.Graphics.Tests.dll</c>，
/// 避開 <c>MSTest.TestAdapter</c> 之 <c>SHA1.Create()</c> 在 BoringSSL 環境下觸發 OpenSSL SIGABRT。
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        string? filter = null;
        bool verbose = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--filter" && i + 1 < args.Length)
            {
                filter = args[++i];
            }
            else if (args[i].StartsWith("--filter=", StringComparison.Ordinal))
            {
                filter = args[i]["--filter=".Length..];
            }
            else if (args[i] == "--verbose")
            {
                verbose = true;
            }
        }

        Assembly testAssembly = typeof(HardwareAndImagingRegressionTests).Assembly;
        Console.WriteLine($"Morion AndroidTestRunner | Assembly={testAssembly.GetName().Name} | Filter='{filter ?? ""}' | Verbose={verbose}");

        var sw = Stopwatch.StartNew();
        InvokeAssemblyInitialize(testAssembly);

        int passed = 0;
        int failed = 0;
        int skipped = 0;

        Type[] testClasses = testAssembly.GetTypes()
            .Where(static t => t.GetCustomAttribute<TestClassAttribute>() is not null && !t.IsAbstract)
            .OrderBy(static t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        foreach (Type type in testClasses)
        {
            bool classIgnored = type.GetCustomAttribute<IgnoreAttribute>() is not null;

            MethodInfo[] testMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(static m => m.GetCustomAttribute<TestMethodAttribute>() is not null)
                .OrderBy(static m => m.Name, StringComparer.Ordinal)
                .ToArray();

            MethodInfo[] classInitMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(static m => m.GetCustomAttribute<ClassInitializeAttribute>() is not null)
                .ToArray();

            MethodInfo[] initMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(static m => m.GetCustomAttribute<TestInitializeAttribute>() is not null)
                .ToArray();

            MethodInfo[] cleanupMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(static m => m.GetCustomAttribute<TestCleanupAttribute>() is not null)
                .ToArray();

            MethodInfo[] classCleanupMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(static m => m.GetCustomAttribute<ClassCleanupAttribute>() is not null)
                .ToArray();

            bool ranAnyInClass = false;
            bool classInitialized = false;
            Exception? classInitError = null;
            foreach (MethodInfo method in testMethods)
            {
                string fullName = $"{type.Name}.{method.Name}";
                if (!string.IsNullOrWhiteSpace(filter) &&
                    !fullName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !(type.FullName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                if (classIgnored || method.GetCustomAttribute<IgnoreAttribute>() is not null)
                {
                    skipped++;
                    if (verbose) Console.WriteLine($"[SKIP] {fullName} ([Ignore])");
                    continue;
                }

                object?[][] argSets = ResolveTestArgumentSets(method);

                foreach (object?[] callArgs in argSets)
                {
                    if (!classInitialized)
                    {
                        classInitialized = true;
                        ranAnyInClass = true;
                        classInitError = TryInvokeClassInitialize(classInitMethods);
                    }

                    string displayArgs = callArgs.Length > 0
                        ? $"({string.Join(", ", callArgs.Select(static a => a?.ToString() ?? "null"))})"
                        : string.Empty;
                    string label = $"{fullName}{displayArgs}";

                    if (classInitError is not null)
                    {
                        failed++;
                        Console.WriteLine($"[FAIL] {label}: ClassInitialize {classInitError.GetType().Name}: {classInitError.Message}");
                        continue;
                    }

                    RunOutcome outcome = ExecuteSingleTest(type, method, callArgs, initMethods, cleanupMethods, verbose, label);
                    switch (outcome)
                    {
                        case RunOutcome.Passed:
                            passed++;
                            if (verbose) Console.WriteLine($"[PASS] {label}");
                            break;
                        case RunOutcome.Skipped:
                            skipped++;
                            if (verbose) Console.WriteLine($"[SKIP] {label}");
                            break;
                        case RunOutcome.Failed:
                            failed++;
                            break;
                    }
                }
            }

            if (ranAnyInClass)
            {
                foreach (MethodInfo cc in classCleanupMethods)
                {
                    try
                    {
                        cc.Invoke(null, null);
                    }
                    catch (Exception ex)
                    {
                        Exception inner = Unwrap(ex);
                        Console.WriteLine($"[WARN] ClassCleanup {type.Name}.{cc.Name}: {inner.GetType().Name}: {inner.Message}");
                    }
                }
            }
        }

        sw.Stop();
        int total = passed + failed + skipped;
        Console.WriteLine($"Summary: Passed={passed}, Failed={failed}, Skipped={skipped}, Total={total}, Elapsed={sw.Elapsed}");
        return failed == 0 ? 0 : 1;
    }

    private enum RunOutcome
    {
        Passed,
        Skipped,
        Failed
    }

    private static void InvokeAssemblyInitialize(Assembly assembly)
    {
        foreach (Type type in assembly.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.GetCustomAttribute<AssemblyInitializeAttribute>() is null) continue;
                ParameterInfo[] parameters = method.GetParameters();
                object?[] args = parameters.Length == 1 ? [null] : [];
                method.Invoke(null, args);
            }
        }
    }

    private static Exception? TryInvokeClassInitialize(MethodInfo[] classInitMethods)
    {
        foreach (MethodInfo ci in classInitMethods)
        {
            try
            {
                ParameterInfo[] parameters = ci.GetParameters();
                object?[] args = parameters.Length == 1 ? [null] : [];
                InvokeMaybeAsync(ci, null, args);
            }
            catch (Exception ex)
            {
                return Unwrap(ex);
            }
        }
        return null;
    }

    private static object?[][] ResolveTestArgumentSets(MethodInfo method)
    {
        var sets = new List<object?[]>();

        foreach (Attribute attr in method.GetCustomAttributes(inherit: true))
        {
            if (attr is ITestDataSource dataSource)
            {
                IEnumerable<object?[]>? rows = dataSource.GetData(method);
                if (rows is not null)
                {
                    foreach (object?[] row in rows)
                    {
                        sets.Add(row);
                    }
                }
            }
        }

        return sets.Count > 0 ? [.. sets] : [[]];
    }

    private static RunOutcome ExecuteSingleTest(
        Type type,
        MethodInfo method,
        object?[] callArgs,
        MethodInfo[] initMethods,
        MethodInfo[] cleanupMethods,
        bool verbose,
        string label)
    {
        object? instance = null;
        Exception? testException = null;
        bool inconclusive = false;

        try
        {
            instance = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException($"無法建立測試類別實例：{type.FullName}");

            foreach (MethodInfo init in initMethods)
            {
                InvokeMaybeAsync(init, instance, []);
            }

            InvokeMaybeAsync(method, instance, callArgs);
        }
        catch (Exception ex)
        {
            Exception inner = Unwrap(ex);
            if (inner is AssertInconclusiveException)
            {
                inconclusive = true;
                if (verbose) Console.WriteLine($"  -> Inconclusive: {inner.Message}");
            }
            else
            {
                testException = inner;
            }
        }
        finally
        {
            if (instance is not null)
            {
                foreach (MethodInfo cleanup in cleanupMethods)
                {
                    try
                    {
                        InvokeMaybeAsync(cleanup, instance, []);
                    }
                    catch (Exception ex)
                    {
                        Exception inner = Unwrap(ex);
                        if (testException is null && !inconclusive)
                        {
                            testException = inner;
                        }
                        else if (verbose)
                        {
                            Console.WriteLine($"  -> Cleanup warning ({label}): {inner.GetType().Name}: {inner.Message}");
                        }
                    }
                }
            }
        }

        if (testException is not null)
        {
            Console.WriteLine($"[FAIL] {label}: {testException.GetType().Name}: {testException.Message}");
            string? trace = testException.StackTrace;
            if (!string.IsNullOrEmpty(trace))
            {
                foreach (string line in trace.Split('\n').Take(4))
                {
                    Console.WriteLine($"       {line.Trim()}");
                }
            }
            return RunOutcome.Failed;
        }

        return inconclusive ? RunOutcome.Skipped : RunOutcome.Passed;
    }

    private static void InvokeMaybeAsync(MethodInfo method, object? instance, object?[] args)
    {
        object? ret = method.Invoke(instance, args);
        if (ret is Task task)
        {
            task.GetAwaiter().GetResult();
        }
        else if (ret is ValueTask valueTask)
        {
            valueTask.AsTask().GetAwaiter().GetResult();
        }
    }

    private static Exception Unwrap(Exception ex)
    {
        Exception cur = ex;
        while (cur is TargetInvocationException tie && tie.InnerException is not null)
        {
            cur = tie.InnerException;
        }
        return cur;
    }
}
