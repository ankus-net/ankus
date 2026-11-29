# Packaging

This extension ports pgrx's `packaging` example: `ankus package` builds RPM and
DEB packages beside the staged files on Linux.

The project sets `AnkusRpmPackage`, so the RPM uses the default layout, and
`AnkusDebPackage` with `AnkusDebDescription` and `AnkusDebDepends`, which replace
those defaults of the DEB. The other fields come from the project's
`Description`, `PackageLicenseExpression` and `Authors`.

```console
ankus package --pg-config /path/to/pg_config
```

The RPM installs into the PGDG layout, `/usr/pgsql-XX/`, and the DEB into the
Debian layout, `/usr/lib/postgresql/XX/` and `/usr/share/postgresql/XX/`. Pass
`--no-distrib-packages` to stage the files only.
