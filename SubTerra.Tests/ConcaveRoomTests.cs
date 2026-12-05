using System.IO;
using System.Numerics;
using SubTerra.Models;
using SubTerra.Rendering;
using SubTerra.Services;
using Xunit;

namespace SubTerra.Tests;

public sealed class ConcaveRoomTests
{
    [Theory]
    [InlineData(6, 5, 2, 18, 22)]
    [InlineData(8, 6, 1.5, 18.75, 28)]
    public void ObservedWallsCloseAnLShapeWithCorrectAreaAndPerimeter(float width, float depth, float arm, double area, double perimeter)
    {
        var project = MakeRoom(width, depth, arm);
        var document = project.Structure!;
        var result = RoomPlanner.Build(document, "Поворот");
        Assert.True(result.Room is not null, result.Message);
        var room = result.Room!;
        Assert.Equal(6, room.FloorContour.Length);
        Assert.Equal(area, room.AreaSquareMeters, 5);
        Assert.Equal(perimeter, room.PerimeterMeters, 5);
        Assert.Equal(3, room.MinimumHeight);
        Assert.True(RoomContour.IsConcave(room.FloorContour));
        Assert.True(RoomTopology.Contains(room, new(width - .25f, arm / 2, 1)));
        Assert.True(RoomTopology.Contains(room, new(arm / 2, depth - .25f, 1)));
        Assert.True(RoomTopology.Contains(room, new(arm, arm, 1)));
        Assert.False(RoomTopology.Contains(room, new(width - .25f, depth - .25f, 1)));
        Assert.Equal(Enumerable.Range(3, 6), room.WallSurfaceIds.Order());
        RoomPlanValidation.Validate(document with { Room = room }, default);
    }

    [Fact]
    public void LinkerRefusesMissingWallOrInteriorPointInTheRecess()
    {
        var document = MakeRoom().Structure!;
        var withoutWall = document.Result.Surfaces.Where(s => s.Id != 5).ToArray();
        Assert.Null(RoomPlanner.Build(document with { Result = document.Result with { Surfaces = withoutWall } }, "Открытый").Room);
        Assert.Null(RoomPlanner.Build(document, "Вне контура", interiorPoint: new(4, 4, 0)).Room);
        Assert.NotNull(RoomPlanner.Build(document, "Внутри", interiorPoint: new(4, 1, 0)).Room);
    }

    [Fact]
    public async Task ConcaveEditsKeepOpeningsAndRoundTripWithTheirAutomaticContour()
    {
        var project = MakeRoom();
        var document = project.Structure!;
        var room = RoomPlanner.Build(document, "Г-образная").Room!;
        var doc = document with { Room = room };
        var corner = Array.FindIndex(room.FloorContour, p => p.X == 2 && p.Y == 2);
        Assert.Throws<InvalidDataException>(() => RoomPlanEditor.MoveVertex(doc, corner, -1, 1));
        var adjusted = RoomPlanEditor.MoveVertex(doc, corner, 2.1, 2);
        Assert.True(RoomContour.IsConcave(adjusted.FloorContour));

        var edge = Array.IndexOf(room.WallSurfaceIds, 3);
        var opened = RoomPlanEditor.AddOpening(doc with { Room = adjusted }, edge, 1, 2);
        var edited = (doc with { Room = opened }).NormalizeVersion();
        var directory = WorkspaceFeatureTests.TemporaryDirectory();
        try
        {
            var file = Path.Combine(directory, "l-room.subterra");
            var storage = new SessionStorage();
            await storage.SaveAsync(file, (project with { Structure = edited }).ToSession(), 1);
            var recovered = (await storage.LoadAsync(file)).Project!.Structure!.Room!;
            Assert.True(RoomPlanValidation.Same(opened, recovered));
            var gap = Assert.Single(recovered.Gaps, g => g.IsConfirmedOpening);
            Assert.Equal(3, gap.WallSurfaceId);
            Assert.Equal(edge, gap.EdgeIndex);
            Assert.Equal(room.FloorContour, recovered.AutomaticPlan!.FloorContour);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ReconstructionCoversBothArmsOfTheRoomWithoutFillingItsRecess()
    {
        var project = MakeRoom();
        var doc = project.Structure!;
        var room = RoomPlanner.Build(doc, "Г-образная").Room!;
        var preview = RoomReconstructionBuilder.Build(project, doc with { Room = room }, new(LimitToRoom: true));
        Assert.True(preview.HasRoomShell);
        var triangles = preview.FloorTriangles.Chunk(3).Select(indices => indices.Select(i => preview.Scan.Points[i].Position).ToArray()).ToArray();
        Assert.NotEmpty(triangles);
        Assert.Contains(triangles, triangle => triangle.All(p => p.X > 4 && p.Y < 2));
        Assert.Contains(triangles, triangle => triangle.All(p => p.Y > 3 && p.X < 2));
        Assert.All(triangles, triangle => Assert.True(RoomContour.ContainsTriangle(room.FloorContour, triangle[0], triangle[1], triangle[2])));
        Assert.False(RoomContour.ContainsTriangle(room.FloorContour, new(1.9f, 2.4f, 0), new(2.4f, 1.9f, 0), new(1.9f, 1.9f, 0)));
    }

    private static ScanProject MakeRoom(float width = 6, float depth = 5, float arm = 2)
    {
        Vector3[] contour = [new(0, 0, 0), new(width, 0, 0), new(width, arm, 0), new(arm, arm, 0), new(arm, depth, 0), new(0, depth, 0)];
        var id = Guid.NewGuid();
        var points = new List<ScanPoint>();
        var surfaces = new List<StructureSurface>();
        void Add(StructureSurfaceKind kind, Vector3 normal, IEnumerable<Vector3> positions)
        {
            var samples = positions.Select(position =>
            {
                var sample = new StructureSample(new(id, points.Count), position);
                points.Add(new(position.X, position.Y, position.Z, 1));
                return sample;
            }).ToArray();
            var center = samples.Select(s => s.Position).Aggregate(Vector3.Zero, (a, b) => a + b) / samples.Length;
            var offset = -Vector3.Dot(normal, samples[0].Position);
            var (boundary, area) = PlanePatch.Boundary(new(normal, offset, center), samples.Select(s => s.Position).ToArray());
            surfaces.Add(new(surfaces.Count + 1, kind, normal, offset, center, boundary, area, 0, samples));
        }

        var floor = (from row in Enumerable.Range(0, (int)(depth * 4) + 1)
                     from column in Enumerable.Range(0, (int)(width * 4) + 1)
                     let x = column * .25f let y = row * .25f where x <= arm || y <= arm
                     select new Vector3(x, y, 0)).ToArray();
        Add(StructureSurfaceKind.Floor, Vector3.UnitZ, floor);
        Add(StructureSurfaceKind.Ceiling, Vector3.UnitZ, floor.Select(p => p + Vector3.UnitZ * 3));
        for (var i = 0; i < contour.Length; i++)
        {
            var a = contour[i]; var b = contour[(i + 1) % contour.Length];
            var columns = (int)MathF.Ceiling(Vector3.Distance(a, b) * 5);
            Add(StructureSurfaceKind.Wall, Vector3.Normalize(Vector3.Cross(b - a, Vector3.UnitZ)),
                from column in Enumerable.Range(0, columns + 1) from level in Enumerable.Range(0, 16)
                select Vector3.Lerp(a, b, (float)column / columns) + Vector3.UnitZ * (level * .2f));
        }
        var scan = new ImportedScan { Metadata = new("l-room.ply", ScanUnit.Meters, ScanUpAxis.Z, 0, 0, 0) { IsSynthetic = true }, Points = points.ToArray() };
        var project = new ScanProject([new(id, "Учебная комната", scan)], id, scan.Metadata);
        var analysis = StructureProvenance.Create(project, new(surfaces.ToArray(), points.Count, points.Count, new()));
        return project with { Structure = RoomPlannerTests.Review(analysis) };
    }
}
