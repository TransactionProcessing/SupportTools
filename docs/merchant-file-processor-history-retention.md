# Merchant File Processor history retention

The service runs cleanup at startup and every 24 hours by default. Eligible
files and runs move to `history.sqlite` after 7 days. Archived records are
deleted at 14 days from their original processing/completion timestamp.
Dates and filters use UTC. Daily execution can delay deletion by one interval.

## Configuration

Set the `HistoryRetention` section in appsettings or use environment variables
such as `HistoryRetention__ArchiveDirectory`.

| Setting | Default | Meaning |
| --- | --- | --- |
| ArchiveDirectory | history-archive | Directory relative to the application base directory, or an absolute path |
| ArchiveAfterDays | 7 | Age at which eligible live history moves |
| RetainDays | 14 | Total age before archive deletion |
| CleanupIntervalHours | 24 | Time between cleanup attempts |
| BatchSize | 50 | Maximum parent records per batch |

The archive age must be positive and less than the total retention period.
Use a dedicated local directory writable by the service account. Restrict
access to authorised operators because file contents and line data can contain
sensitive information. Ensure sufficient free disk space for both databases.
The archive is tied to the source database identity. Do not point another
processor database at the same archive.

## Safety and support

The worker protects current-day and future scheduled slots, pending successful
uploads, and successful uploads whose merchant run has not succeeded. Run
records remain live while matching file records remain. Protected records can
exceed the retention period. Configuration tables are never archived.

Each batch commits and verifies the archive before deleting the live rows.
If interrupted, the next attempt replaces the same archived IDs and retries
the live deletion. Cleanup errors are logged and retried on the next interval.
The logs report row counts and estimated UTF-8 payload bytes. Persisted errors
are limited to 2,048 characters. Full exceptions remain in application logs.

Open **Operations → History archive** to search by UTC date, merchant ID or
file name and inspect file line statuses. The screen is read-only. Deleted
records are no longer available through the application. SQLite may retain
unused pages, and backups or filesystem snapshots have their own retention
policies. Apply the required retention policy to those separately.

## Disk space

New databases use incremental auto-vacuum. Cleanup requests up to 128 free
pages per database per cycle. SQLite can also reuse free pages for new data.
Existing databases with auto-vacuum disabled require a one-time conversion.
With the normal service configuration available, stop the service, back up
the live database, ensure sufficient temporary disk space, and run the
deployed application with `--enable-incremental-vacuum`. Restart the service
after it exits successfully. This conversion runs a full SQLite `VACUUM`,
which can block writes and require substantial temporary space. Routine
cleanup never runs a full `VACUUM`.
