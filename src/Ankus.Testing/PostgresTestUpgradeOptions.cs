using System;
using System.Collections.Generic;
using Ankus.PgConfig;

namespace Ankus.Testing;

/// <summary>
/// Selects the installation that <c>pg_upgrade</c> moves a stopped cluster to, and the upgraded server's settings.
/// </summary>
public sealed class PostgresTestUpgradeOptions
{
    /// <summary>
    /// Gets the installation to upgrade to, such as a <see cref="PostgresTestInstallation"/> with the extension's files,
    /// or null to choose one by <see cref="PostgresMajor"/> or <see cref="PgConfigPath"/>.
    /// </summary>
    public PostgresInstallation? Installation
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the PostgreSQL major version, from 13 through 19, to upgrade to when <see cref="Installation"/> is null. It is
    /// found as <see cref="PostgresTestClusterOptions.PostgresMajor"/> describes.
    /// </summary>
    public int? PostgresMajor
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the <c>pg_config</c> of the installation to upgrade to when <see cref="Installation"/> is null.
    /// </summary>
    public string? PgConfigPath
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the upgraded server's <c>postgresql.conf</c> settings, or null to keep the original cluster's
    /// <see cref="PostgresTestClusterOptions.PostgreSqlConfiguration"/>.
    /// </summary>
    /// <remarks>
    /// <c>pg_upgrade</c> runs the new server with these settings, so they must load what the old cluster uses, such as
    /// an extension's library for the new major, and for PostgreSQL 17 and later the logical slots it carries over need
    /// <c>wal_level = logical</c>. As <c>pg_upgrade</c> copies no configuration files, settings that
    /// <c>ALTER SYSTEM</c> made on the original are not carried over.
    /// </remarks>
    public IReadOnlyList<string>? PostgreSqlConfiguration
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the time the upgrade may take, from <c>initdb</c> through <c>pg_upgrade</c> to the upgraded server's start.
    /// The default is ten minutes.
    /// </summary>
    /// <remarks>
    /// The server starts and stops within <c>pg_upgrade</c> count against this time. Their <c>pg_ctl</c> waits longer,
    /// through a <c>PGCTLTIMEOUT</c> of this time plus the cluster's
    /// <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> and 30 seconds, so a server still starting when the
    /// upgrade ends keeps <c>pg_ctl</c> as its parent and can be ended.
    /// </remarks>
    public TimeSpan Timeout
    {
        get;
        init;
    } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets the parent of the upgraded cluster's data directory, or null for the original's.
    /// </summary>
    internal string? DataDirectoryBase
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the directory that the upgraded cluster's <c>initdb -L</c> reads, or null for the target installation's.
    /// </summary>
    internal string? SharedDirectory
    {
        get;
        init;
    }
}
