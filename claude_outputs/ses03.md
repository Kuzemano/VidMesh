What it is

A static class in the VidMesh.Shared namespace, like your records. Every service gets the same hashing code from it, so a chunk always has the same name everywhere. A chunk's hash does two jobs: it is the file name on disk and in URLs, and it is the integrity check. If services spelled the hash differently, chunks would look missing or corrupt.

Members

Member: HexLength
Signature: const int = 64
What it does: A SHA-256 hash is 32 bytes, which is 64 hex characters
────────────────────────────────────────
Member: Compute
Signature: string Compute(ReadOnlySpan<byte>)
What it does: Hashes a buffer and returns lowercase hex. A byte[] converts to the
  span automatically, so callers don't need to do anything
────────────────────────────────────────
Member: ComputeAsync
Signature: Task<string> ComputeAsync(Stream, CancellationToken = default)
What it does: Hashes a stream from its current position to the end, reading it in
  pieces instead of loading it into memory. It is for large inputs
────────────────────────────────────────
Member: IsValid
Signature: bool IsValid(string?)
What it does: True only for exactly 64 characters, all 0-9 or a-f. It accepts null
  and returns false for it
────────────────────────────────────────
Member: Matches
Signature: bool Matches(ReadOnlySpan<byte>, string expected)
What it does: Not in the plan. It computes the hash and compares it to the expected
  one, and is false if the expected string is malformed

Design decisions

- Lowercase only, enforced. Convert.ToHexStringLower (from .NET 9) produces lowercase. IsValid rejects uppercase on purpose, so a hash has exactly one spelling. Windows's Get-FileHash prints uppercase, which is why the plan's curl tests use .ToLower().
- IsValid protects the disk. The node builds file paths from the hash in the URL, like DataPath/ab/cd/<hash>. Validating first means a request like /chunks/../../x can never become a path. The test with ../../ plus 58 characters (64 long) confirms it is rejected because . and / aren't hex.
- SearchValues<char> for the character check. SearchValues is a pre-built, vectorized lookup set. It is cached in a static field, so each validation allocates nothing.
- Why Matches exists. The Gateway, the Storage Node's ChunkStore and the replication endpoint all do "hash these bytes and compare with the expected value". The helper keeps those call sites to one line. The comparison is ordinary Ordinal, not constant-time, because a chunk hash isn't a secret.
- ComputeAsync has a cancellation token. It defaults to none, so callers that don't need one can ignore it. The plan only needs the buffer version for chunks, but the stream version is cheap and useful for uploads.

How I verified it

I made a throwaway console project in the scratchpad folder that references VidMesh.Shared. It lives outside your repo, so nothing was added to the solution.

┌──────────────────────────────────────────────────────────────────┬───────────────┐
│                              Check                               │    Result     │
├──────────────────────────────────────────────────────────────────┼───────────────┤
│ Compute("abc") equals the published SHA-256 test vector          │ PASS          │
│ (ba7816bf…15ad)                                                  │               │
├──────────────────────────────────────────────────────────────────┼───────────────┤
│ Compute(empty) equals the empty-input vector (e3b0c442…b855)     │ PASS          │
├──────────────────────────────────────────────────────────────────┼───────────────┤
│ ComputeAsync gives the same result as Compute                    │ PASS          │
├──────────────────────────────────────────────────────────────────┼───────────────┤
│ IsValid: real hash accepted                                      │ PASS          │
├──────────────────────────────────────────────────────────────────┼───────────────┤
│ IsValid: null, empty, "abc", uppercase, non-hex character,       │ PASS (6       │
│ ../../… all rejected                                             │ checks)       │
├──────────────────────────────────────────────────────────────────┼───────────────┤
│ Matches: correct bytes and tampered bytes                        │ PASS (2       │
│                                                                  │ checks)       │
└──────────────────────────────────────────────────────────────────┴───────────────┘

Not done

- No unit test project. The plan doesn't include one, so the checks ran only in the scratch project and aren't in your repo. If you want them kept, I can add a VidMesh.Tests project.
- Next in Phase 1: Task 1.5 (the cluster-key filter, options and handler) and Task 1.6 (ServiceDefaults).