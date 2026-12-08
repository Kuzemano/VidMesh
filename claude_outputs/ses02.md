I rewrote docs/implementation-plan.md for .NET 10, explained every service and task, and added much more detail.

Why --use-controllers: dotnet new webapi creates a Minimal API project by default, where every endpoint is a lambda in Program.cs. The --use-controllers flag gives you controller classes and the setup lines to use them instead; you said you wanted controllers, and this is how the template provides them. Both styles run on the same engine at about the same speed. Controllers suit this project because each protocol (P1–P6) gets its own class. You can also put an attribute like [RequireClusterKey] on a single action, which matters because the Coordinator has both public and internal endpoints.

What changed in the document:
- New section A explains each .NET piece the phases rely on: what it is, why the project uses it, and the usual mistake with it. It covers controllers, service lifetimes, settings classes, background services, HTTP clients, the upload queue, EF Core with SQLite, the memory cache, API docs and CORS.
- Every task now follows What / Why / How / Watch out, and names the file, the .NET methods and the config keys with their environment variable names.
- Specific to .NET 10:
  - dotnet new sln now creates a .slnx file.
  - The template no longer includes Swagger, so the plan adds Scalar as the test UI.
  - Docker images are Ubuntu 24.04, run as a non-root user and listen on port 8080 by default.
  - Small newer helpers: Convert.ToHexStringLower for the hash and Guid.CreateVersion7() for time-ordered video IDs.
- Problems that cost hours if you hit them blind:
  - Locale: parse and write segment durations with CultureInfo.InvariantCulture. On a PC set to Macedonian regional settings, the decimal separator can break both the playlist parsing and the playlist itself.
  - ffmpeg freezing: if nobody reads ffmpeg's error output while it runs, it can hang forever.
  - Background services: an unhandled exception in one stops the whole app, so every loop needs a try/catch.
  - SQLite: it can't sort by DateTimeOffset, so store dates as UTC DateTime.
  - Docker volumes: with the non-root user, a volume folder not created and owned in the image causes permission denied.
  - Upload limits: Kestrel and the form parser each have their own size limit, and both must be raised.
  - Report calls: a report sent with the request's cancellation token gets cancelled when the response finishes.
  - Build: Windows obj folders copied into a Linux Docker build break dotnet restore.

I haven't run any of this. Two details to check when you get there: the Scalar UI address (/scalar) can differ by package version, and the ffmpeg winget package name (Gyan.FFmpeg) is from memory.
