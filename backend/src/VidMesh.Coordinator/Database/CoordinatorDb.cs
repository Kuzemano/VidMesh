using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace VidMesh.Coordinator;

/// <summary>
/// The Coordinator's SQLite database: videos, their segments, and which node holds which chunk.
/// Scoped (one per request). Background services must create their own scope; a DbContext is not thread-safe.
/// </summary>
public class CoordinatorDb(DbContextOptions<CoordinatorDb> options) : DbContext(options)
{
    public DbSet<Video> Videos => Set<Video>();
    public DbSet<Segment> Segments => Set<Segment>();
    public DbSet<ChunkLocation> ChunkLocations => Set<ChunkLocation>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        // SQLite hands DateTime back with Kind = Unspecified, which JSON writes WITHOUT the trailing "Z".
        // Everything we store is UTC, so say so on the way out.
        var utc = new ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        model.Entity<Video>(e =>
        {
            e.HasKey(v => v.Id);
            e.Property(v => v.Title).HasMaxLength(200);
            e.Property(v => v.Status).HasConversion<string>().HasMaxLength(16); // readable "Ready" in the .db file
            e.Property(v => v.CreatedAt).HasConversion(utc);
            e.HasIndex(v => v.CreatedAt); // GET /videos lists newest first
        });

        model.Entity<Segment>(e =>
        {
            e.HasKey(s => new { s.VideoId, s.Index });
            e.Property(s => s.Hash).HasMaxLength(64);
            e.HasIndex(s => s.Hash); // repair and "is this chunk still used" look segments up by hash
            e.HasOne(s => s.Video).WithMany(v => v.Segments).HasForeignKey(s => s.VideoId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<ChunkLocation>(e =>
        {
            e.HasKey(c => new { c.Hash, c.NodeId }); // the same copy can't be recorded twice
            e.Property(c => c.Hash).HasMaxLength(64);
            e.HasIndex(c => c.NodeId); // reconcile-on-register loads everything one node holds
        });
    }
}
