using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ankus.Generators.Tests;

public sealed partial class PgFunctionGeneratorTests
{
    /// <summary>
    /// A consumer receives callback dispatch support from its provider without importing provider initialization methods.
    /// </summary>
    /// <param name="intermediary">Whether an ordinary class library forwards the callback requirement.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NativeCallbacksInReferencedProvidersRetainConsumerDispatch(bool intermediary)
    {
        (Compilation provider, ImmutableArray<Diagnostic> diagnostics) = Generate(CallbackTypeSource + """
            public static partial class CallbackProvider
            {
                [Ankus.PgNativeCallback(nameof(Handle))]
                public static partial Hook Target { get; }
                private static long Handle(int first, long second) => second + first;
                [Ankus.PgModuleLoad]
                public static void RegisterProvider() { }
            }
            """);
        AssertInitializationCompilationSucceeds(provider, diagnostics);
        Assert.AreEqual("1", ManifestValue(provider, "Ankus.NativeCallbacks"));
        string registration = Assert.ContainsSingle(provider.GetTypeByMetadataName("Ankus.Generated.ExtensionDispatchers")!.GetMembers()).Name;
        using var providerBytes = new MemoryStream();
        Assert.IsTrue(provider.Emit(providerBytes, cancellationToken: context.CancellationToken).Success);
        MetadataReference reference = MetadataReference.CreateFromImage(providerBytes.ToArray());
        if (intermediary)
        {
            Compilation facade = GenerateWithReference("CallbackFacade", """
                public static class CallbackFacade
                {
                    public static nint Address() => CallbackProvider.Target.Address;
                }
                """, reference);
            Assert.AreEqual("1", ManifestValue(facade, "Ankus.NativeCallbacks"));
            using var facadeBytes = new MemoryStream();
            Assert.IsTrue(facade.Emit(facadeBytes, cancellationToken: context.CancellationToken).Success);
            reference = MetadataReference.CreateFromImage(facadeBytes.ToArray());
        }

        Compilation consumer = GenerateWithReference("CallbackConsumer",
            "public static class Consumer { [Ankus.PgFunction] public static int Answer() => 42; }", reference);
        Assert.AreEqual("1", ManifestValue(consumer, "Ankus.NativeCallbacks"));
        string native = ManifestValue(consumer, "Ankus.NativeSource");
        Assert.Contains("ankus_dispatch_native_callback(", native);
        Assert.Contains("MemoryContext recovery = ankus_error_recovery_context(caller);", native);
        // The managed callback writes the whole error when it fails and a failed recovery frame replaces it, so the
        // dispatcher doesn't clear it, and the recovery frame releases only diagnostics a failing status reported.
        Assert.Contains("AnkusError error_buffer;\n    AnkusError *error = &error_buffer;\n    AnkusNativeCallbackContext context", native);
        Assert.Contains("if (status != 0)\n            ankus_release_error(error);\n\n        *error = frame->failure;", native);
        int dispatch = native.IndexOf("ankus_dispatch_native_callback(AnkusManagedNativeCallback callback", StringComparison.Ordinal);
        Assert.DoesNotContain("sizeof(AnkusError)", native[dispatch..native.IndexOf("PG_END_TRY();", dispatch, StringComparison.Ordinal)]);
        Assert.Contains("caller_identity != 0 && ankus_memory_context_by_id(caller_identity) == NULL", native);
        Assert.Contains("ankus_fork_host_enter();", native);

        // Nested dispatch, such as a hook saved as its own previous hook, checks PostgreSQL's stack depth before
        // entering managed code, and every exit path restores the nesting count. A callback that succeeds sets no
        // jump buffer; a failure is raised under a guard whose cleanup runs in the same order.
        AssertOrdered(native[dispatch..],
        [
            "if (ankus_native_callback_depth > 0)", "check_stack_depth();", "if (callback == NULL)", "ANKUS_SIGNAL_ROUTING_READY();",
            "ankus_native_callback_depth++;", "ankus_fork_host_enter();", "ANKUS_MANAGED_INVOKE(", "if (likely(status == 0))",
            "ankus_native_callback_depth--;", "ANKUS_FINALLY_RESTORE(", "ankus_fork_host_exit();", "return;",
            "PG_TRY();", "ankus_raise_error(error);", "PG_FINALLY();", "ankus_native_callback_depth--;", "ANKUS_FINALLY_RESTORE(",
            "ankus_release_error(error);", "ankus_fork_host_exit();", "PG_END_TRY();",
        ]);
        Assert.DoesNotContain("PG_TRY", native[dispatch..native.IndexOf("if (likely(status == 0))", dispatch, StringComparison.Ordinal)]);
        Assert.DoesNotContain("ankus_error_clear", native[dispatch..native.IndexOf("PG_END_TRY();", dispatch, StringComparison.Ordinal)]);
        Assert.Contains("RhEnableForkSupport();", native);
        Assert.DoesNotContain(registration, native);
        Assert.DoesNotContain("ankus_ensure_module_loaded", native);
        ISymbol initialization = Assert.ContainsSingle(consumer.GetTypeByMetadataName("Ankus.Generated.ExtensionDispatchers")!
            .GetMembers().Where(static member => member.Name.EndsWith("_initialize", StringComparison.Ordinal)));
        AssertOrdered(native[native.IndexOf("static void\nankus_ensure_initialized(void)\n{", StringComparison.Ordinal)..],
            [$"{initialization.Name}();", "RhEnableForkSupport();", "ankus_initialization_state = 2;"]);
        Assert.Contains("_PG_init", ManifestValue(consumer, "Ankus.Exports"));
        Assert.DoesNotContain("NativeCallbackProperties.g.cs", consumer.SyntaxTrees.Select(static tree => Path.GetFileName(tree.FilePath)));
    }

    /// <summary>
    /// Compiles an extension with a real emitted metadata reference and verifies its complete generated C#.
    /// </summary>
    private Compilation GenerateWithReference(string name, string source, MetadataReference reference)
    {
        CSharpCompilation input = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(source, cancellationToken: context.CancellationToken)], s_references.Add(reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PgFunctionGenerator().AsSourceGenerator());
        driver.RunGeneratorsAndUpdateCompilation(input, out Compilation output, out ImmutableArray<Diagnostic> diagnostics, context.CancellationToken);
        AssertInitializationCompilationSucceeds(output, diagnostics);
        return output;
    }
}
