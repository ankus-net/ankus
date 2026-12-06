using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace Ankus.Generators.Tests;

public sealed partial class PgFunctionGeneratorTests
{
    /// <summary>
    /// Every managed callback family receives the independent memory capability and restores it inside the native error boundary.
    /// </summary>
    /// <param name="source">A minimal extension exercising one callback family.</param>
    /// <param name="managedParameters">The ordered managed ABI parameter types.</param>
    /// <param name="nativeParameters">The matching ordered native ABI parameter types.</param>
    [TestMethod]
    [DataRow("public static class Functions { [Ankus.PgFunction] public static string Name() => Ankus.PgMemoryContext.Current.Name; }",
        "Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,nint,nint",
        "const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, AnkusMemoryApi *, FunctionCallInfo")]
    [DataRow("public static class Functions { [Ankus.PgFunction] public static void Run() { Ankus.PgMemoryContext.Current.Run(() => { }); } }",
        "Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,nint,nint",
        "const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, AnkusMemoryApi *, FunctionCallInfo")]
    [DataRow("public static class Functions { [Ankus.PgOperator(\"@+\")][Ankus.PgCast] public static string Render(int value) => Ankus.PgMemoryContext.Current.Name; }",
        "Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,nint,nint",
        "const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, AnkusMemoryApi *, FunctionCallInfo")]
    [DataRow("public static class Functions { [Ankus.PgFunction] public static System.Collections.Generic.IEnumerable<string> Names() { yield return Ankus.PgMemoryContext.Current.Name; } }",
        "int,nint*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,nint,nint",
        "int, void **, const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, AnkusMemoryApi *, FunctionCallInfo")]
    [DataRow("public static class Functions { [Ankus.PgTrigger] public static Ankus.PgHeapTuple? Audit(Ankus.PgTriggerContext context) { Ankus.PgMemoryContext.Current.Run(() => { }); return context.New; } }",
        "Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,nint",
        "const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, AnkusMemoryApi *")]
    [DataRow("public static class Functions { [Ankus.PgEventTrigger] public static void Audit(Ankus.PgEventTriggerContext context) { Ankus.PgMemoryContext.Current.Run(() => { }); } }",
        "Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,nint",
        "const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, AnkusMemoryApi *")]
    [DataRow("[Ankus.PgAggregate(InitialCondition = \"0\")] public sealed class Total : Ankus.IPgAggregate<int,int> { " +
        "public static int Transition(Ankus.PgAggregateContext context,int state, int value) => Ankus.PgMemoryContext.Current.Run(() => state + value); }",
        "Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeCallError*,nint,Ankus.CompilerServices.NativeValue*,int,nint,nint,nint",
        "const AnkusValue *, AnkusValue *, AnkusError *, AnkusExecute, const AnkusValue *, int, void *, void *, AnkusMemoryApi *")]
    [DataRow("public static class Functions { [Ankus.PgInitialize] public static void Initialize() { Ankus.PgMemoryContext.Current.Run(() => { }); } }",
        "Ankus.CompilerServices.NativeCallError*,nint,nint,nint,nint",
        "AnkusError *, AnkusGucReadBinding, AnkusExecute, AnkusInitializationLog, AnkusMemoryApi *")]
    [DataRow("public static partial class Settings { [Ankus.PgGucInt(\"demo.value\", 1, \"Value\", Check = nameof(Check))] public static partial int Value { get; } public static Ankus.PgGucCheckResult<int> Check(int value, Ankus.PgGucSource source) => new(Ankus.PgMemoryContext.Current.Run(() => value)); }",
        "int,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,int,Ankus.CompilerServices.NativeCallError*,nint,nint,nint,nint",
        "int, AnkusValue *, AnkusValue *, int, AnkusError *, AnkusGucRead, AnkusExecute, AnkusGucLog, AnkusMemoryApi *")]
    [DataRow("public static partial class Settings { [Ankus.PgGucInt(\"demo.value\", 1, \"Value\", Assign = nameof(Assign))] public static partial int Value { get; } public static void Assign(int value, Ankus.PgGucExtra? extra) { Ankus.PgMemoryContext.Current.Run(() => { }); } }",
        "int,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,int,Ankus.CompilerServices.NativeCallError*,nint,nint,nint,nint",
        "int, AnkusValue *, AnkusValue *, int, AnkusError *, AnkusGucRead, AnkusExecute, AnkusGucLog, AnkusMemoryApi *")]
    [DataRow("public static partial class Settings { [Ankus.PgGucInt(\"demo.value\", 1, \"Value\", Show = nameof(Show))] public static partial int Value { get; } public static string Show(int value, Ankus.PgGucExtra? extra) => Ankus.PgMemoryContext.Current.Name; }",
        "int,Ankus.CompilerServices.NativeValue*,Ankus.CompilerServices.NativeValue*,int,Ankus.CompilerServices.NativeCallError*,nint,nint,nint,nint",
        "int, AnkusValue *, AnkusValue *, int, AnkusError *, AnkusGucRead, AnkusExecute, AnkusGucLog, AnkusMemoryApi *")]
    public void GeneratedCallbacksBindMemoryWithinExceptionBoundary(string source, string managedParameters, string nativeParameters)
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate(source);
        AssertMemoryCompilationSucceeds(compilation, diagnostics);
        IMethodSymbol callback = Assert.ContainsSingle(compilation.GetTypeByMetadataName("Ankus.Generated.ExtensionDispatchers")!
            .GetMembers().OfType<IMethodSymbol>().Where(static method => !method.ReturnsVoid && method.GetAttributes().Any(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")));
        Assert.AreEqual(managedParameters, string.Join(',', callback.Parameters.Select(static parameter => parameter.Type.ToDisplayString())));
        Assert.AreEqual(SpecialType.System_Int32, callback.ReturnType.SpecialType);
        AttributeData entry = Assert.ContainsSingle(callback.GetAttributes());
        Assert.AreEqual("System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute", entry.AttributeClass!.ToDisplayString());
        Assert.AreEqual(callback.Name, entry.NamedArguments.Single(static argument => argument.Key == "EntryPoint").Value.Value);
        Assert.AreEqual("System.Runtime.CompilerServices.CallConvCdecl",
            Assert.IsInstanceOfType<ITypeSymbol>(Assert.ContainsSingle(entry.NamedArguments.Single(static argument => argument.Key == "CallConvs").Value.Values).Value).ToDisplayString());
        MethodDeclarationSyntax syntax = Assert.IsInstanceOfType<MethodDeclarationSyntax>(callback.DeclaringSyntaxReferences.Single().GetSyntax(context.CancellationToken));
        string bindings = callback.Parameters[0].Name switch
        {
            "phase" or "error" => "execute, read, log, memory",
            "operation" => "execute, memory, operation == 3",
            _ => "execute, memory",
        };
        AssertMemoryCallbackScope(syntax, bindings);
        string native = ManifestValue(compilation, "Ankus.NativeSource");
        Assert.Contains($"extern int {callback.Name}({nativeParameters});", native);
        Assert.Contains("ankus_memory_initialize(&memory);", native);
        string nativeInvocation = callback.Parameters[0].Name switch
        {
            "phase" => "&frame->error, ankus_guc_read, NULL, ankus_guc_log, &memory));",
            "operation" => "backend ? ankus_spi_execute : NULL, &memory, function_call));",
            "error" => $"ANKUS_MANAGED_INVOKE(status, error, {callback.Name}(error, ankus_read_guc,\n" +
                       "            IsTransactionState() ? ankus_spi_execute : NULL, ankus_initialization_log, &memory));",
            _ when callback.Parameters.Any(static parameter => parameter.Name == "owner") => "scope->owner, (void *) ankus_aggregate_api, &memory));",
            _ when source.Contains("PgTrigger", StringComparison.Ordinal) || source.Contains("PgEventTrigger", StringComparison.Ordinal)
                => "ANKUS_MANAGED_INVOKE(status, error, callback(arguments, result, error, ankus_spi_execute, &memory));",
            _ => $"ANKUS_MANAGED_INVOKE(status, &error, {callback.Name}(arguments, &result, &error, ankus_spi_execute, &memory, fcinfo));",
        };
        Assert.Contains(nativeInvocation, native);
        Assert.Contains("ankus_memory_invoke(", native);
        Assert.Contains("ankus_capture_error(data, error);", native);
    }

    /// <summary>
    /// Iterator creation, advancement, normal disposal, and abort disposal all execute under the same per-call memory guard.
    /// </summary>
    [TestMethod]
    public void SetMemoryScopeEnclosesCreationAdvancementAndBothDisposalModes()
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate("""
            public static class Functions
            {
                [Ankus.PgFunction]
                public static System.Collections.Generic.IEnumerable<int> Rows() => new[] { 1, 2 };
            }
            """);
        AssertMemoryCompilationSucceeds(compilation, diagnostics);
        IMethodSymbol callback = Assert.ContainsSingle(compilation.GetTypeByMetadataName("Ankus.Generated.ExtensionDispatchers")!
            .GetMembers().OfType<IMethodSymbol>());
        MethodDeclarationSyntax syntax = Assert.IsInstanceOfType<MethodDeclarationSyntax>(callback.DeclaringSyntaxReferences.Single().GetSyntax(context.CancellationToken));
        TryStatementSyntax guarded = AssertMemoryCallbackScope(syntax, "execute, memory, operation == 3");
        IfStatementSyntax dispose = Assert.IsInstanceOfType<IfStatementSyntax>(guarded.Block.Statements[1]);
        Assert.AreEqual("operation is 2 or 3", dispose.Condition.ToString());
        Assert.AreSequenceEqual(["global::Ankus.CompilerServices.NativeSet.Dispose(ref *iterator);", "return 0;"],
            Assert.IsInstanceOfType<BlockSyntax>(dispose.Statement).Statements.Select(static statement => statement.ToString()));
        IfStatementSyntax create = Assert.IsInstanceOfType<IfStatementSyntax>(guarded.Block.Statements[2]);
        Assert.AreEqual("operation == 0", create.Condition.ToString());
        Assert.AreSequenceEqual(["*iterator = global::Ankus.CompilerServices.NativeSet.Create<int>(global::Functions.@Rows());", "return 0;"],
            Assert.IsInstanceOfType<BlockSyntax>(create.Statement).Statements.Select(static statement => statement.ToString()));
        IfStatementSyntax next = Assert.IsInstanceOfType<IfStatementSyntax>(guarded.Block.Statements[3]);
        Assert.AreEqual("!global::Ankus.CompilerServices.NativeSet.MoveNext<int>(*iterator, out int value)", next.Condition.ToString());
        Assert.AreEqual("return 2;", Assert.ContainsSingle(Assert.IsInstanceOfType<BlockSyntax>(next.Statement).Statements).ToString());
    }

    /// <summary>
    /// Aggregate state release receives a fresh memory envelope independently of the original transition callback.
    /// </summary>
    [TestMethod]
    public void AggregateStateReleaseNativeAbiCarriesIndependentMemoryCapability()
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate("""
            [Ankus.PgAggregate]
            public sealed class Total : Ankus.IPgAggregate<Ankus.PgAggregateState<int>?,int>,
                Ankus.IPgFinalizingAggregate<Ankus.PgAggregateState<int>?,System.ValueTuple,int>
            {
                public static Ankus.PgAggregateState<int> Transition(Ankus.PgAggregateContext context,Ankus.PgAggregateState<int>? state, int value)
                    => new((state?.Value ?? 0) + value);

                public static int Final(Ankus.PgAggregateContext context,Ankus.PgAggregateState<int>? state,System.ValueTuple direct) => state?.Value ?? 0;
            }
            """);
        AssertMemoryCompilationSucceeds(compilation, diagnostics);
        string native = ManifestValue(compilation, "Ankus.NativeSource").ReplaceLineEndings("\n");
        Assert.Contains("typedef int (*AnkusAggregateRelease)(void *, AnkusError *, AnkusExecute, AnkusMemoryApi *);", native);
        Assert.Contains("ankus_memory_initialize(&memory);\n    ankus_memory_protect(&protection, state->cleanup_owner, true);", native);
        Assert.Contains("AnkusAggregateRelease release = state->release;", native);
        Assert.Contains("ANKUS_MANAGED_INVOKE(status, &error, release(handle, &error, ankus_spi_execute, &memory));", native);
        Assert.Contains("ankus_memory_protection = protection.previous;\n        ankus_aggregate_scope = previous;", native);
        Assert.Contains("state = MemoryContextAllocZero(TopMemoryContext, sizeof(AnkusAggregateState));", native);
        Assert.Contains("MemoryContextRegisterResetCallback(state->cleanup_owner, &state->reset);", native);
        Assert.Contains("((AggState *) fcinfo->context)->ss.ps.state->es_query_cxt : scope->owner;", native);
        Assert.Contains("*output = handle;", native);
        Assert.Contains("arguments[index].integral = (intptr_t) DatumGetPointer(PG_GETARG_DATUM(index));", native);
        Assert.Contains("datum = (Datum) (uintptr_t) result->integral;", native);
        Assert.Contains("ankus_aggregate_scope = previous;\n        pfree(state);", native);
        Assert.DoesNotContain("ankus_aggregate_owners", native);
    }

    /// <summary>
    /// Native-only registration must not emit an unused memory dispatcher or start a managed memory scope.
    /// </summary>
    /// <param name="source">A declaration with no author managed callback.</param>
    [TestMethod]
    [DataRow("[Ankus.PgEnum] public enum Mode { First, Last }")]
    [DataRow("[assembly: Ankus.PgGucPrefix(\"demo\")]")]
    [DataRow("public static partial class Settings { [Ankus.PgGucInt(\"demo.value\", 1, \"Value\")] public static partial int Value { get; } }")]
    public void NativeOnlyDeclarationsOmitMemoryDispatch(string source)
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate(source);
        AssertMemoryCompilationSucceeds(compilation, diagnostics);
        string native = ManifestValue(compilation, "Ankus.NativeSource");
        Assert.DoesNotContain("ankus_memory_invoke(", native);
        Assert.DoesNotContain("ankus_memory_initialize(", native);
        Assert.DoesNotContain("AnkusMemoryApi memory", native);
        INamedTypeSymbol dispatchers = compilation.GetTypeByMetadataName("Ankus.Generated.ExtensionDispatchers")!;
        Assert.IsEmpty(dispatchers.GetMembers().OfType<IMethodSymbol>().Where(static method => method.GetAttributes()
            .Any(static attribute => attribute.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")));
    }

    /// <summary>
    /// Verifies that one callback scope enters every capability inside the exception boundary, before conversion and
    /// user code, and that the finally block leaves it on every path.
    /// </summary>
    /// <param name="callback">The generated unmanaged callback.</param>
    /// <param name="bindings">The scope entry's exact arguments.</param>
    /// <returns>The guarded body for callback-specific semantic assertions.</returns>
    private static TryStatementSyntax AssertMemoryCallbackScope(MethodDeclarationSyntax callback, string bindings)
    {
        ParameterSyntax memory = callback.ParameterList.Parameters.Single(static parameter => parameter.Identifier.ValueText == "memory");
        Assert.AreEqual("memory", memory.Identifier.ValueText);
        Assert.AreEqual("nint", memory.Type!.ToString());
        BlockSyntax body = Assert.IsInstanceOfType<BlockSyntax>(callback.Body);
        TryStatementSyntax guarded = Assert.ContainsSingle(body.Statements.OfType<TryStatementSyntax>());
        Assert.AreSame(guarded, body.Statements.Last());
        Assert.AreSequenceEqual(["global::Ankus.CompilerServices.NativeCallbackScope callbackScope = default;"],
            body.Statements.SkipLast(1).Select(static statement => statement.ToString()));
        Assert.AreEqual($"callbackScope = global::Ankus.CompilerServices.NativeCallbackScope.Enter({bindings});", guarded.Block.Statements[0].ToString());
        string[] invoked = [.. body.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(static invocation => invocation.Expression.ToString())];
        Assert.HasCount(1, invoked.Where(static expression => expression == "global::Ankus.CompilerServices.NativeCallbackScope.Enter"));
        Assert.HasCount(1, invoked.Where(static expression => expression == "callbackScope.Exit"));
        Assert.DoesNotContain(static expression => expression is
            "global::Ankus.CompilerServices.NativeBackend.Enter" or "global::Ankus.CompilerServices.NativeBackend.Exit" or
            "global::Ankus.CompilerServices.NativeGuc.Enter" or "global::Ankus.CompilerServices.NativeGuc.Exit" or
            "global::Ankus.CompilerServices.NativeLog.Enter" or "global::Ankus.CompilerServices.NativeLog.Exit" or
            "global::Ankus.CompilerServices.NativeMemoryContext.Enter" or "global::Ankus.CompilerServices.NativeMemoryContext.Exit", invoked);
        CatchClauseSyntax failure = Assert.ContainsSingle(guarded.Catches);
        Assert.AreEqual("global::System.Exception", failure.Declaration!.Type.ToString());
        Assert.AreSequenceEqual(["global::Ankus.CompilerServices.NativeError.Write(exception, error);", "return 1;"],
            failure.Block.Statements.Select(static statement => statement.ToString()));
        FinallyClauseSyntax cleanup = Assert.IsInstanceOfType<FinallyClauseSyntax>(guarded.Finally);
        Assert.AreEqual("callbackScope.Exit();", Assert.ContainsSingle(cleanup.Block.Statements).ToString());
        return guarded;
    }

    /// <summary>
    /// Emits the consumer assembly and rejects compiler warnings as well as generator failures.
    /// </summary>
    /// <param name="compilation">The updated consumer compilation.</param>
    /// <param name="diagnostics">The generator diagnostics.</param>
    private void AssertMemoryCompilationSucceeds(Compilation compilation, ImmutableArray<Diagnostic> diagnostics)
    {
        Assert.IsEmpty(diagnostics, string.Join(Environment.NewLine, diagnostics));
        Assert.IsEmpty(compilation.GetDiagnostics(context.CancellationToken).Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning));
        using var assembly = new MemoryStream();
        EmitResult emitted = compilation.Emit(assembly, cancellationToken: context.CancellationToken);
        Assert.IsEmpty(emitted.Diagnostics.Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning));
        Assert.IsTrue(emitted.Success);
    }
}
