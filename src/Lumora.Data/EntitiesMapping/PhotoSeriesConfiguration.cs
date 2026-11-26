using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Lumora.Domain.Entities;

namespace Lumora.Data.EntitiesMapping;

// Serien (ADR-0078 Punkt 11, Stufe 2, Migration AddPhotoSeries): nur neue Tabellen — kein Neuaufbau bestehender
// (FK-Kaskaden-Lehre aus ADR-0045/0048). Fremdschlüssel ohne Navigationen (ADR-0004).

internal sealed class PhotoSeriesConfiguration : IEntityTypeConfiguration<PhotoSeries>
{
    public void Configure(EntityTypeBuilder<PhotoSeries> b)
    {
        b.ToTable("PhotoSeries");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedOnAdd();
        b.Property(x => x.Kind).HasConversion<int>();
        b.Property(x => x.SuggestedMethod).HasConversion<int>();
        b.Property(x => x.SuggestedProjection).HasConversion<int?>();
        b.Property(x => x.State).HasConversion<int>();
        b.Property(x => x.ReasonsJson).IsRequired();
        b.Property(x => x.Signature).IsRequired();
        b.Property(x => x.FirstCapturedAt).HasConversion(ValueConverters.NullableDateTimeToUnixSeconds);
        b.Property(x => x.LastCapturedAt).HasConversion(ValueConverters.NullableDateTimeToUnixSeconds);
        b.Property(x => x.DetectedAtUtc).HasConversion(ValueConverters.DateTimeToUnixSeconds);
        b.Property(x => x.ChangedAtUtc).HasConversion(ValueConverters.DateTimeToUnixSeconds);

        // Bibliothek oder Ordner weg → Serie weg; CoverFileId ohne Fremdschlüssel (beim Lesen geprüft)
        b.HasOne<Library>()
            .WithMany()
            .HasForeignKey(x => x.LibraryId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Folder>()
            .WithMany()
            .HasForeignKey(x => x.FolderId)
            .OnDelete(DeleteBehavior.Cascade);

        // Serien-Leiste, Chip „n neu“, Zeitachse: je Bibliothek nach Zustand und Zeit; Ordner für Abgleich und Kaskade
        b.HasIndex(x => new { x.LibraryId, x.State, x.FirstCapturedAt }).HasDatabaseName("IX_PhotoSeries_Library_State_First");
        b.HasIndex(x => x.FolderId).HasDatabaseName("IX_PhotoSeries_Folder");
    }
}

internal sealed class PhotoSeriesItemConfiguration : IEntityTypeConfiguration<PhotoSeriesItem>
{
    public void Configure(EntityTypeBuilder<PhotoSeriesItem> b)
    {
        b.ToTable("PhotoSeriesItems");
        b.HasKey(x => new { x.SeriesId, x.FileId });
        b.Property(x => x.Origin).HasConversion<int>();

        // Serie weg → ihre Zeilen weg; ein Foto weg → nur seine Zeile (Datei-Operationen sichern Origin 1/2 in FileLinkUndo)
        b.HasOne<PhotoSeries>()
            .WithMany()
            .HasForeignKey(x => x.SeriesId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne<MediaFile>()
            .WithMany()
            .HasForeignKey(x => x.FileId)
            .OnDelete(DeleteBehavior.Cascade);

        // Rahmen je Kachel (Serie einer FileId), „Gleiche Serie“ und die Kaskade über den Index
        b.HasIndex(x => x.FileId).HasDatabaseName("IX_PhotoSeriesItems_File");
    }
}

internal sealed class FileCaptureDetailsConfiguration : IEntityTypeConfiguration<FileCaptureDetails>
{
    public void Configure(EntityTypeBuilder<FileCaptureDetails> b)
    {
        b.ToTable("FileCaptureDetails");
        b.HasKey(x => x.FileId);
        b.Property(x => x.FileId).ValueGeneratedNever();
        b.Property(x => x.SourceModifiedAtUtc).HasConversion(ValueConverters.DateTimeToUnixSeconds);
        b.Property(x => x.ReadAtUtc).HasConversion(ValueConverters.DateTimeToUnixSeconds);

        b.HasOne<MediaFile>()
            .WithOne()
            .HasForeignKey<FileCaptureDetails>(x => x.FileId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SeriesFolderScanConfiguration : IEntityTypeConfiguration<SeriesFolderScan>
{
    public void Configure(EntityTypeBuilder<SeriesFolderScan> b)
    {
        b.ToTable("SeriesFolderScans");
        b.HasKey(x => x.FolderId);
        b.Property(x => x.FolderId).ValueGeneratedNever();
        b.Property(x => x.Signature).IsRequired();
        b.Property(x => x.ScannedAtUtc).HasConversion(ValueConverters.DateTimeToUnixSeconds);

        b.HasOne<Folder>()
            .WithOne()
            .HasForeignKey<SeriesFolderScan>(x => x.FolderId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
