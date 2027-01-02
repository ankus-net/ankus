# Native declaration catalogs

The generated `pg13.json` through `pg19.json` files retain native node tags,
structs/unions, fields, typedefs, enums and node cast sets from pgrx: commit
`357d7580436f0b637d81741aa68fdb1a4c3d394d` (pgrx 0.20.1) for PostgreSQL 15
through 19, and `fc91c63ebad11784647b50ee7e265c1fd9c9924f` (pgrx 0.19.3) for 13
and 14, which pgrx 0.20 dropped. They preserve complete bindgen type
expressions and do not assert physical sizes or offsets. Physical layouts must
come from the selected PostgreSQL headers and target toolchain.

The matching `pg13.raw.json` through `pg19.raw.json` files inventory foreign
functions, globals and top-level reference constants from that same commit.
Functions retain parameter order, complete callback and array expressions,
return types, variadic markers, ABI and declaration attributes. Globals retain
their declared type and mutability. `NativeSymbol` preserves `link_name`, including
pgrx's `__pgrx_cshim` symbols; those names are not PostgreSQL exports. Hook aliases
resolve through the corresponding type catalog. Both inventories preserve each
major's own signatures instead of applying the newest signature to older servers.

Selected-header helpers supplement declarations missing from a major's foreign
inventory. This includes `pg_add_s32_overflow` from `common/int.h` on all seven
majors. The compiler measures its actual signature and the native call uses the
installed header implementation; the pinned inventories remain unchanged.
Helpers that some majors declare as functions and others define only as
function-like macros, such as `TupleDescAttr` before PostgreSQL 18, are listed in
`NativeBindingHeaderTransitions.cs` and wrapped where they are macros. Each
wrapper uses the prototype of the nearest major that declares the function with
the macro's arity. With the wrappers written out in `NativeBindingHeaderHelpers.cs`,
they cover all 276 such helpers in the headers of PostgreSQL 13.23 through 19
RC1, and every wrapper compiles there with and without assertions. Minor
releases can also turn a macro into a function: 14.25, 15.20, 16.16 and 17.12
did so for `HeapTupleHeaderGetTypMod`, and those and 18.7 for
`DatumGetHeapTupleHeader` and `DatumGetHeapTupleHeaderCopy`. Their entries name
those releases, and a build wraps the macro only when its installation's
headers lack the function, as on 13.23, 14.24 and 18.6.

pgrx's generated bindings leave out `libpq/libpq-be.h` and `libpq/auth.h`, and
pgrx-pg-sys declares `ClientAuthentication_hook` and `Port` by hand in its `libpq`
module. The selected headers here also include `libpq/auth.h`, which declares the
hook on every major and lays `Port` out from that installation's headers. A server
built with GSSAPI includes its headers from `libpq-be.h`; when they are missing the
declarations compile as for a server without GSSAPI, which leaves `Port`'s layout
unchanged because it reaches GSSAPI state through a pointer. A server built with
OpenSSL needs the OpenSSL headers, since PostgreSQL 13 through 17 declare `Port`'s
OpenSSL fields only with them.

`ReferenceConstants` retain unevaluated expressions from pgrx's reference build.
They include configuration values and platform-specific widths. Never use them
as measurements of the extension's selected target; use its headers and compiler.
The raw inventory records its source revision and is loaded independently of the
node layout graph.

| PostgreSQL input | Foreign functions | Foreign globals | Reference constants |
|---|---:|---:|---:|
| 13 | 8,666 | 552 | 5,664 |
| 14 | 9,058 | 580 | 6,353 |
| 15 | 9,377 | 597 | 7,141 |
| 16 | 9,711 | 617 | 7,206 |
| 17 | 9,882 | 638 | 7,340 |
| 18 | 10,272 | 684 | 7,518 |
| 19 | 10,493 | 747 | 7,629 |

The reference server versions are 13.23, 14.24, 15.20, 16.16, 17.12, 18.7 and
19.0. The OID catalog uses the same pgrx revisions; SQLSTATE generation reads
PostgreSQL's `REL_13_23`, `REL_14_25`, `REL_15_20`, `REL_16_16`, `REL_17_12`,
`REL_18_7` and `REL_19_0` tags. Selected-header measurements
remain authoritative for each consumer's installation.

Regenerate catalogs and attribution with `eng/Ankus.Bindings.cs`. Regenerate each
`pgXX.h` directly from that major's installed PostgreSQL server headers with
`eng/Ankus.Headers.cs`. The manifest generation follows each major's pinned pgrx
release: 0.20.1 adds `datatype/timestamp.h`, `common/scram-common.h`,
`utils/errcodes.h` and `utils/timeout.h` and drops the PostgreSQL 13 suffix. It
does not copy pgrx's already-generated output. The binding app's check
mode compares those source-derived files with the pinned pgrx release bytes as a
separate drift guard. Do not edit generated inputs by hand. Builds derive their
own declarations from the selected headers, described below; these pinned files
are the reference those derivations are compared against. They are not
evidence that all raw PostgreSQL functions, globals, callbacks or node APIs are
implemented.

## Header-derived catalogs

The build tool can also derive each major's type catalog and its foreign
function and global inventory from the installed headers instead of pgrx's
generated bindings. Clang 20 or later serializes the manifest's AST, and a
worker reads it through the compiler's own libclang, as bindgen does. It follows
pgrx 0.19.3's bindgen configuration: PostgreSQL's include directories and the
`PGERROR` and `SIG*` items are allowlisted with every type they reference, the
blocklists apply, enums become constant modules except the rustified
`NodeTag`, nested anonymous types take their parent's name, and union members
that cannot be copied are wrapped in `ManuallyDrop`. It also reproduces the forms
that depend on how bindgen parses a declaration. A tag declared at file scope
but never defined is an empty forward declaration, and one named only inside
another record has an `_address` byte. Bitfield units and `__bindgen_padding_N`
fields follow bindgen's layout tracker over Clang's record layouts. Callback
types keep their parameter names, and a parameter written as `va_list` keeps
its aliases. Functions follow bindgen's codegen: the first declaration of a
name wins, hidden functions and variadic static functions are skipped, a static
function links to pgrx's C shim wrapper as `name__pgrx_cshim`, `noreturn`
functions return `!`, and documentation comments become `#[doc]` attributes.
A variable whose initializer Clang evaluates is a constant rather than a
global.

Reference constants come from the same translation unit. Every object-like
macro is evaluated in definition order with a port of the cexpr expression
evaluator bindgen uses, so later macros see earlier ones, while pgrx's ignored
macros and function-like macros define nothing. The allowlisted ones are typed
as bindgen types them: integers as `u32`, or `i32` when negative, widening to
64 bits when needed; characters as `u8`; floating-point numbers as `f64`; and
strings as C string literals. A redefined macro keeps its first value, and
pgrx's built-in OID constants become `Oid`.

Against the pgrx 0.19.3 catalogs, for PostgreSQL 13.23, 14.24, 15.19, 16.15,
17.11, 18.6 and 19 beta 4 on Linux x64, the derived catalogs match the pinned
ones, apart from formatting, except
where the installation was configured differently from pgrx's reference
build: assert-only declarations, configure options such as `USE_ICU`, NLS and
liburing declarations, version strings, the default port and socket directory,
Debian's `extension_destdir` patch, and the C library's own `_IO_FILE` layout.
Against a PostgreSQL 19 beta 4 built by `ankus init` like pgrx's reference,
only the C library layout, the port and the version string differ. pgrx
re-exports `yytoken_kind_t` for 13 through 15 with `pub use`, and the pinned
catalogs record it as an alias so both sources agree.

For 15 through 19 the derivation follows pgrx 0.20.1's configuration. pgrx
0.20 moved to bindgen 0.73, which aligns a record with bitfields as a whole and
names its one alignment field `_bindgen_align`, and trims a documentation
comment's leading whitespace. It removed the blocklist entries for helpers it
used to port by hand, so static functions such as `MemoryContextSwitchTo`,
`GETSTRUCT`, `heap_getattr`, `varsize_any` and the `TransactionIdPrecedes`
family are bound. The compiler evaluates the macro constants bindgen can't, and
a name only an assert-enabled or only a release build declares is left out of
both. Against the pinned 0.20.1 catalogs, 15.20, 16.16, 17.12, 18.7 and 19.0
then differ only in the C library's `_IO_FILE` layout, the port, the version
string, 19's `HAVE_MEMSET_EXPLICIT` and pgrx's generation marker. 13 and 14 keep
0.19.3's configuration.

Extension builds use the derived catalogs. `binding-sources` derives them with
the build's own Clang options and libclang and caches them by the preprocessed
manifest, toolchain and build tool, so a reused binding still reflects the
selected headers. The pinned catalogs remain the reference for this comparison
and for the build tool's own tests. Compare an installation's derived catalogs with
the pinned ones using `eng/Ankus.Bindings.cs -- --headers`.
