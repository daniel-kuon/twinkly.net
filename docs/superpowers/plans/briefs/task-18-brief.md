### Task 18: Backup hardening + backup at upload (Core) + small store fix (Effects)

Spec: "Movie backup", "Movie backup at upload".

1. Hash framing (ruled, no backups exist yet): SHA-256 over UTF-8 `"{Fps}|{LedsPerFrame}|{FrameCount}|{ByteFormat}|{RawFrames.Length}\n"` FIRST, then RawFrames. Update tests.
2. `MovieBackup.RecordUploadAsync(DeviceInfo device, DownloadedMovie movie, CancellationToken ct = default) -> Task<string> /* hash */`: saves like a backup sighting (index entry with DeviceId, MovieName, MovieId = "upload:" + hash if unknown), skip-if-present semantics. Document that the app must call it before uploading (Twinkly cannot export movies).
3. Concurrency: a lock file `<root>/.lock` (FileShare.None, retry ~5 s then IOException with a clear message) held for the whole BackupAsync/RecordUploadAsync; re-load the index under the lock before modifying.
4. finally-block index save: an IO error there goes into the report's Errors (not replacing the original exception / not losing the report), except on cancellation where the original OperationCanceledException propagates.
5. Twinkly list parsing lives in TwinklyDevice — DO NOT touch Twinkly files (Task 17 owns them); skip the unique_id fallback here (Task 17 does it).
6. Effects `MusicAnalysisStore.Load`: also wrap NotSupportedException into InvalidDataException (one-line + test).
**Tests:** framing (metadata/bytes boundary cannot collide: two movies differing only by moving a byte between RawFrames and fps text produce different hashes); RecordUpload then BackupAsync of a VirtualDevice holding the same movie → AlreadyPresent; lock: two MovieBackup instances on the same root run concurrently → both complete, index contains both entries; finally IO error surfaces in Errors.
Commit: `fix(core): backup hash framing, upload backup, folder lock`.
