# Parallel scan lightweight lock

This extension ports pgrx's `parallel_scan_lwlock` example. A parallel custom
scan produces the integers 1 to N for tables whose names start with `counted`,
and the leader and its workers claim each integer from a counter that a
lightweight lock protects in the scan's dynamic shared memory.

It must be loaded through `shared_preload_libraries`, which registers the
lock's tranche:

```sql
CREATE EXTENSION ankus_parallel_scan_lwlock;
CREATE TABLE counted (value bigint, process integer);
SET ankus_parallel_scan_lwlock.rows = 1000;
SELECT process, count(*) FROM counted GROUP BY process;
```

| pgrx | Ankus |
| --- | --- |
| `DsmLwLockTranche` registered by `pg_shmem_init!` | `PgDsmLwLockTranche` registered by `PgSharedMemory.Initialize` in `[PgModuleLoad]` |
| `ParallelScanLwLock` in the scan's DSM | A `PgDsmLwLock<long>` field of the scan's shared memory |
| `initialize_dsm_and_register_leader` | `PgDsmLwLock<T>.Initialize` in `InitializeShared` |
| `exclusive()` | `PgCustomScanSharedMemory<T>.Exclusive` |
| A parallel foreign scan | A parallel custom scan |
