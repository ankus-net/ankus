using System.Globalization;
using System.Text.RegularExpressions;

namespace Ankus.Generators.Tests;

/// <summary>
/// Verifies that the native memory bridge and the runtime number each operation the same way.
/// </summary>
[TestClass]
public sealed partial class NativeMemoryOperationTests
{
    /// <summary>
    /// Every native operation has one number, which the runtime's operation of the same name also uses, and message
    /// channels, latches and file systems keep the numbers after the one roles use.
    /// </summary>
    [TestMethod]
    public void NativeAndManagedOperationsAgree()
    {
        string source = NativeMemoryBridge.Source.ReplaceLineEndings("\n");
        int start = source.IndexOf("typedef enum AnkusMemoryOperation", StringComparison.Ordinal);
        int end = source.IndexOf("} AnkusMemoryOperation;", start, StringComparison.Ordinal);
        Dictionary<string, int> native = OperationPattern().Matches(source[start..end])
            .ToDictionary(static match => match.Groups[1].Value, static match => int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        Type type = typeof(PgLatch).Assembly.GetType("Ankus.CompilerServices.NativeMemoryOperation", throwOnError: true)!;
        Dictionary<int, string> managed = Enum.GetValues(type).Cast<object>()
            .ToDictionary(static value => Convert.ToInt32(value, CultureInfo.InvariantCulture), static value => value.ToString()!);
        Assert.HasCount(native.Count, native.Values.Distinct());
        Assert.HasCount(Enum.GetNames(type).Length, managed);
        Assert.AreSequenceEqual(native.Values.Order(), managed.Keys.Order());
        Assert.AreSequenceEqual(native.OrderBy(static pair => pair.Value).Select(static pair => ManagedName(pair.Key)),
            managed.OrderBy(static pair => pair.Key).Select(static pair => pair.Value));
        Assert.AreEqual(51, native["ANKUS_MEMORY_MESSAGE_QUEUE"]);
        Assert.AreEqual(52, native["ANKUS_MEMORY_LATCH"]);
        Assert.AreEqual(53, native["ANKUS_MEMORY_FILE_SYSTEM"]);
    }

    /// <summary>
    /// Converts a native operation name to the runtime's, including the five the runtime names differently.
    /// </summary>
    private static string ManagedName(string native) => native switch
    {
        "ANKUS_MEMORY_EMPTY" => "IsEmpty",
        "ANKUS_MEMORY_STRINGINFO" => "StringInfo",
        "ANKUS_MEMORY_SHARED" => "SharedMemory",
        "ANKUS_MEMORY_SPIN" => "SpinLock",
        "ANKUS_MEMORY_WORKER" => "BackgroundWorker",
        _ => string.Concat(native["ANKUS_MEMORY_".Length..].Split('_')
            .Select(static word => word[..1] + word[1..].ToLowerInvariant())),
    };

    [GeneratedRegex(@"(ANKUS_MEMORY_\w+) = (\d+)")]
    private static partial Regex OperationPattern();
}
