using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lumora.Data.Migrations
{
    /// <summary>
    /// Serien (ADR-0078 Punkt 11, Stufe 2): neue Tabellen PhotoSeries (→ Libraries bzw. Folders, ON DELETE CASCADE), PhotoSeriesItems
    /// (→ PhotoSeries bzw. Files, beide CASCADE) mit Index IX_PhotoSeriesItems_File, FileCaptureDetails (Aufnahmeangaben → Files,
    /// CASCADE) und SeriesFolderScans (Stand je Ordner → Folders, CASCADE). Nur CREATE TABLE/INDEX — bestehende Tabellen bleiben
    /// unverändert.
    /// </summary>
    public partial class AddPhotoSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FileCaptureDetails",
                columns: table => new
                {
                    FileId = table.Column<int>(type: "INTEGER", nullable: false),
                    SubSecMs = table.Column<int>(type: "INTEGER", nullable: true),
                    ExposureTime = table.Column<double>(type: "REAL", nullable: true),
                    FNumber = table.Column<double>(type: "REAL", nullable: true),
                    Iso = table.Column<int>(type: "INTEGER", nullable: true),
                    ExposureBias = table.Column<double>(type: "REAL", nullable: true),
                    ExposureMode = table.Column<int>(type: "INTEGER", nullable: true),
                    FocalLength35 = table.Column<double>(type: "REAL", nullable: true),
                    FocusDistance = table.Column<double>(type: "REAL", nullable: true),
                    GimbalYaw = table.Column<double>(type: "REAL", nullable: true),
                    GimbalPitch = table.Column<double>(type: "REAL", nullable: true),
                    GimbalRoll = table.Column<double>(type: "REAL", nullable: true),
                    FlightYaw = table.Column<double>(type: "REAL", nullable: true),
                    SourceModifiedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    ReadAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FileCaptureDetails", x => x.FileId);
                    table.ForeignKey(
                        name: "FK_FileCaptureDetails_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PhotoSeries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LibraryId = table.Column<int>(type: "INTEGER", nullable: false),
                    FolderId = table.Column<int>(type: "INTEGER", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    SuggestedMethod = table.Column<int>(type: "INTEGER", nullable: false),
                    SuggestedProjection = table.Column<int>(type: "INTEGER", nullable: true),
                    Confidence = table.Column<double>(type: "REAL", nullable: false),
                    ReasonsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ItemCount = table.Column<int>(type: "INTEGER", nullable: false),
                    FirstCapturedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    LastCapturedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    CoverFileId = table.Column<int>(type: "INTEGER", nullable: true),
                    Signature = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<int>(type: "INTEGER", nullable: false),
                    DetectorVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    DetectedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PhotoSeries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PhotoSeries_Folders_FolderId",
                        column: x => x.FolderId,
                        principalTable: "Folders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PhotoSeries_Libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "Libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SeriesFolderScans",
                columns: table => new
                {
                    FolderId = table.Column<int>(type: "INTEGER", nullable: false),
                    Signature = table.Column<string>(type: "TEXT", nullable: false),
                    DetectorVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    ScannedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SeriesFolderScans", x => x.FolderId);
                    table.ForeignKey(
                        name: "FK_SeriesFolderScans_Folders_FolderId",
                        column: x => x.FolderId,
                        principalTable: "Folders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PhotoSeriesItems",
                columns: table => new
                {
                    SeriesId = table.Column<int>(type: "INTEGER", nullable: false),
                    FileId = table.Column<int>(type: "INTEGER", nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: true),
                    Origin = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PhotoSeriesItems", x => new { x.SeriesId, x.FileId });
                    table.ForeignKey(
                        name: "FK_PhotoSeriesItems_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PhotoSeriesItems_PhotoSeries_SeriesId",
                        column: x => x.SeriesId,
                        principalTable: "PhotoSeries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PhotoSeries_Folder",
                table: "PhotoSeries",
                column: "FolderId");

            migrationBuilder.CreateIndex(
                name: "IX_PhotoSeries_Library_State_First",
                table: "PhotoSeries",
                columns: new[] { "LibraryId", "State", "FirstCapturedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PhotoSeriesItems_File",
                table: "PhotoSeriesItems",
                column: "FileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FileCaptureDetails");

            migrationBuilder.DropTable(
                name: "PhotoSeriesItems");

            migrationBuilder.DropTable(
                name: "SeriesFolderScans");

            migrationBuilder.DropTable(
                name: "PhotoSeries");
        }
    }
}
