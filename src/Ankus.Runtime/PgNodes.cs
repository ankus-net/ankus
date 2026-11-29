using System;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Creates checked node views over generated PostgreSQL representations and explicit native lifetimes.
/// </summary>
public static class PgNodes
{
    /// <summary>
    /// Tests a raw node pointer's exact tag, treating NULL as no match, as pgrx's <c>PgNode::is_a_ptr</c> does.
    /// </summary>
    /// <param name="node">A node pointer such as a list element or plan field, or NULL.</param>
    /// <param name="tag">The native NodeTag value to compare.</param>
    /// <returns>Whether the pointer is non-NULL and its tag is exactly equal.</returns>
    /// <remarks>
    /// The caller must guarantee that a non-NULL pointer addresses a live node, whose first field is its tag.
    /// </remarks>
    public static unsafe bool DangerousIsA(void* node, uint tag) => node != null && *(uint*)node == tag;

    /// <summary>
    /// Tests a raw node pointer for the tag of a node type, treating NULL as no match, as C's <c>IsA(node, Query)</c> and
    /// pgrx's <c>IsA!</c> do.
    /// </summary>
    /// <typeparam name="T">The generated node type whose own tag to compare, such as <c>Query</c> for <c>T_Query</c>.</typeparam>
    /// <param name="node">A node pointer such as a list element or plan field, or NULL.</param>
    /// <returns>Whether the pointer is non-NULL and its tag is exactly the type's.</returns>
    /// <remarks>
    /// The caller must guarantee that a non-NULL pointer addresses a live node, whose first field is its tag. A node of a
    /// type C derives from <typeparamref name="T"/> has another tag, so it doesn't match; use
    /// <see cref="DangerousTryCast{TTarget}(void*)"/> to accept those too.
    /// </remarks>
    public static unsafe bool DangerousIsA<T>(void* node) where T : unmanaged, IPgNativeTaggedNode => DangerousIsA(node, T.Tag);

    /// <summary>
    /// Casts a raw node pointer when the target's generated cast rules accept its tag, as pgrx's
    /// <c>PgNode::try_cast_ptr</c> does, and returns NULL for NULL or a rejected tag.
    /// </summary>
    /// <typeparam name="TTarget">The generated target node representation.</typeparam>
    /// <param name="node">A node pointer such as a list element or plan field, or NULL.</param>
    /// <returns>The original pointer as the target type, or NULL.</returns>
    /// <remarks>
    /// The result is the same address, so it keeps whatever right to write the input had. The caller must guarantee that a
    /// non-NULL pointer addresses a live node whose complete storage fits the target. Use <see cref="Borrow{T}"/> for a
    /// view that checks storage bounds and lifetime.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No backend callback is active, or the target's ABI doesn't match the server.</exception>
    public static unsafe TTarget* DangerousTryCast<TTarget>(void* node) where TTarget : unmanaged, IPgNativeNode
    {
        _ = NativeNode.Validate<TTarget>();
        return node != null && TTarget.AcceptsTag(*(uint*)node) ? (TTarget*)node : null;
    }

    /// <summary>
    /// Allocates a zeroed native node with its type's own tag, as C's <c>makeNode(Query)</c> and pgrx's <c>makeNode!</c> do.
    /// </summary>
    /// <typeparam name="T">The generated node type, whose tag the node gets.</typeparam>
    /// <param name="context">The allocation owner, or null for the current context.</param>
    /// <returns>An individually owned box, which can transfer ownership to its context.</returns>
    /// <remarks>
    /// The caller must initialize all fields required by subsequent native operations. Pointer fields retain native
    /// lifetime obligations. Native allocator restrictions apply to individual disposal and ownership transfer.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No backend callback is active, or the type's ABI doesn't match the server.</exception>
    public static PgNativeBox<T> DangerousAllocate<T>(PgMemoryContext? context = null) where T : unmanaged, IPgNativeTaggedNode
        => DangerousAllocate<T>(T.Tag, context);

    /// <summary>
    /// Allocates a zeroed native node and writes its caller-supplied tag without invoking a constructor.
    /// </summary>
    /// <typeparam name="T">The complete generated native representation.</typeparam>
    /// <param name="tag">The exact tag appropriate for this complete representation.</param>
    /// <param name="context">The allocation owner, or null for the current context.</param>
    /// <returns>An individually owned box, which can transfer ownership to its context.</returns>
    /// <remarks>
    /// The caller must choose a tag whose complete native representation fits T and initialize all
    /// fields required by subsequent native operations. A base node's accepted cast tags do not
    /// make it large enough to allocate its descendants. Pointer fields retain native lifetime obligations.
    /// Native allocator restrictions apply to individual disposal and ownership transfer.
    /// </remarks>
    public static PgNativeBox<T> DangerousAllocate<T>(uint tag, PgMemoryContext? context = null) where T : unmanaged, IPgNativeNode
    {
        nuint alignment = NativeNode.Validate<T>();
        PgAllocation allocation = (context ?? PgMemoryContext.Current).AllocateZeroed<T>(alignment: alignment);
        try
        {
            allocation.Write(tag);
            return new PgNativeBox<T>(allocation);
        }
        catch (Exception primary)
        {
            try
            {
                allocation.Dispose();
            }
            // codeql[cs/catch-of-all-exceptions] A failed cleanup is reported together with the failure that required it.
            catch (Exception cleanup)
            {
                throw new AggregateException("Initializing a PostgreSQL node and releasing its allocation failed.", primary, cleanup);
            }

            throw;
        }
    }

    /// <summary>
    /// Borrows a node view while retaining the reference's original storage bounds and lifetime anchor.
    /// </summary>
    /// <typeparam name="T">The generated native node representation.</typeparam>
    /// <param name="reference">The initialized complete native value to view.</param>
    /// <returns>A node view without allocation or release rights.</returns>
    /// <remarks>
    /// The representation's complete size, alignment and selected-header ABI are checked. The caller
    /// remains responsible for the validity and lifetime of native pointer members. A tag does not
    /// prove that those members refer to valid objects.
    /// </remarks>
    public static PgNodeReference<T> Borrow<T>(PgNativeReference<T> reference) where T : unmanaged, IPgNativeNode
    {
        ArgumentNullException.ThrowIfNull(reference);
        var result = new PgNodeReference<T>(reference);
        result.Validate();
        return result;
    }
}
