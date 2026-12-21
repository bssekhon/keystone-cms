// Compiled only when KeystoneOffline=true. Mirrors the small part of xUnit the tests use, so the same
// test files run without NuGet. With NuGet available, the real xUnit packages are used instead.
using System.Reflection;

namespace Xunit
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class FactAttribute : Attribute { }

    public sealed class AssertException(string message) : Exception(message);

    public static class Assert
    {
        public static void True(bool condition, string? message = null) { if (!condition) throw new AssertException(message ?? "Expected true."); }
        public static void False(bool condition, string? message = null) { if (condition) throw new AssertException(message ?? "Expected false."); }
        public static void Equal<T>(T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new AssertException($"Expected: {expected}\nActual:   {actual}");
        }
        public static void NotEqual<T>(T expected, T actual)
        {
            if (EqualityComparer<T>.Default.Equals(expected, actual)) throw new AssertException($"Did not expect: {actual}");
        }
        public static void Null(object? value) { if (value is not null) throw new AssertException($"Expected null, got {value}."); }
        public static T NotNull<T>(T? value) where T : class => value ?? throw new AssertException("Expected a value, got null.");
        public static void Contains(string expected, string actual) { if (!actual.Contains(expected)) throw new AssertException($"'{actual}' does not contain '{expected}'."); }
        public static void DoesNotContain(string expected, string actual) { if (actual.Contains(expected)) throw new AssertException($"'{actual}' contains '{expected}'."); }
        public static void Contains<T>(T expected, IEnumerable<T> collection) { if (!collection.Contains(expected)) throw new AssertException($"Collection does not contain {expected}."); }
        public static void DoesNotContain<T>(T expected, IEnumerable<T> collection) { if (collection.Contains(expected)) throw new AssertException($"Collection contains {expected}."); }
        public static void Empty<T>(IEnumerable<T> collection) { if (collection.Any()) throw new AssertException("Expected an empty collection."); }
        public static T Single<T>(IEnumerable<T> collection) { var l = collection.ToList(); return l.Count == 1 ? l[0] : throw new AssertException($"Expected one item, found {l.Count}."); }
        public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T ex) { return ex; }
            catch (Exception ex) { throw new AssertException($"Expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}"); }
            throw new AssertException($"Expected {typeof(T).Name}, but nothing was thrown.");
        }
    }
}

namespace Keystone.Tests.Offline
{
    public static class Runner
    {
        public static async Task<int> Main()
        {
            var tests = typeof(Runner).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods().Where(m => m.GetCustomAttribute<Xunit.FactAttribute>() != null).Select(m => (t, m)))
                .OrderBy(x => x.t.Name).ThenBy(x => x.m.Name).ToList();
            var failed = 0;
            foreach (var (type, method) in tests)
            {
                var name = $"{type.Name}.{method.Name}";
                try
                {
                    var instance = Activator.CreateInstance(type);
                    var result = method.Invoke(instance, null);
                    if (result is Task task) await task;
                    (instance as IDisposable)?.Dispose();
                    Console.WriteLine($"  PASS  {name}");
                }
                catch (Exception ex)
                {
                    failed++;
                    var inner = ex is TargetInvocationException { InnerException: { } i } ? i : ex;
                    Console.WriteLine($"  FAIL  {name}\n        {inner.GetType().Name}: {inner.Message.Replace("\n", "\n        ")}");
                }
            }
            Console.WriteLine($"\n{tests.Count - failed} passed, {failed} failed, {tests.Count} total");
            return failed == 0 ? 0 : 1;
        }
    }
}
