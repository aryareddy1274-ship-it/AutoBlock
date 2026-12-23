using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

using AcadException = Autodesk.AutoCAD.Runtime.Exception;

namespace AutoBlock
{
    public class Commands
    {

        private const double Tol = 0.001;
        private const int Samples = 32;

        // Spatial grid size. This affects search speed,
        // not the final coordinate tolerance.
        private const double CellSize = 1.0;

        private sealed class Shape
        {
            public ObjectId Id;
            public Entity Entity = null!;
            public string Type = "";
            public List<Point3d> Points = new();
            public List<Point3d> Anchors = new();
            public double Length;
            public bool Closed;
        }

        private sealed class Feature
        {
            public Shape Shape = null!;
            public Point3d Point;
            public int Index;
        }

        private sealed class Match
        {
            public HashSet<ObjectId> Ids = new();
            public Point3d Position;
            public Point3d ReferenceOrigin;
            public double Rotation;
            public bool Mirrored;
        }

        private static bool Near(double a, double b)
        {
            return Math.Abs(a - b) <= Tol;
        }

        private static bool SamePoint(Point3d a, Point3d b)
        {
            return a.DistanceTo(b) <= Tol;
        }

        private static double Normalize(double angle)
        {
            double full = 2.0 * Math.PI;
            angle %= full;
            return angle < 0 ? angle + full : angle;
        }

        private static double Angle(Point3d a, Point3d b)
        {
            return Math.Atan2(
                b.Y - a.Y,
                b.X - a.X);
        }

        private static double DistanceXY(Point3d a, Point3d b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double RotationBetween(
            Point3d referenceStart,
            Point3d referenceEnd,
            Point3d candidateStart,
            Point3d candidateEnd,
            bool mirror)
        {
            double dx = referenceEnd.X - referenceStart.X;
            double dy = referenceEnd.Y - referenceStart.Y;

            if (mirror)
                dy = -dy;

            double referenceAngle = Math.Atan2(dy, dx);

            double candidateAngle = Math.Atan2(
                candidateEnd.Y - candidateStart.Y,
                candidateEnd.X - candidateStart.X);

            return Normalize(candidateAngle - referenceAngle);
        }

        private static Point3d Transform(
            Point3d p,
            Point3d origin,
            Point3d target,
            double rotation,
            bool mirror)
        {
            double x = p.X - origin.X;
            double y = p.Y - origin.Y;
            double z = p.Z - origin.Z;

            if (mirror)
                y = -y;

            double c = Math.Cos(rotation);
            double s = Math.Sin(rotation);

            return new Point3d(
                target.X + x * c - y * s,
                target.Y + x * s + y * c,
                target.Z + z);
        }

        private static bool IsSupported(Entity entity)
        {
            return entity is Line ||
                   entity is Arc ||
                   entity is Circle ||
                   entity is Ellipse ||
                   entity is Polyline ||
                   entity is Polyline2d ||
                   entity is Polyline3d ||
                   entity is Spline ||
                   entity is DBPoint;
        }

        private static bool IsClosed(Entity entity)
        {
            return entity switch
            {
                Circle => true,
                Ellipse e => e.Closed,
                Polyline p => p.Closed,
                Polyline2d p => p.Closed,
                Polyline3d p => p.Closed,
                Spline s => s.Closed,
                _ => false
            };
        }

        private static Shape? ReadShape(Entity entity)
        {
            if (!IsSupported(entity))
                return null;

            if (entity is DBPoint dbPoint)
            {
                return new Shape
                {
                    Id = entity.ObjectId,
                    Entity = entity,
                    Type = nameof(DBPoint),
                    Length = 0,
                    Closed = false,
                    Points = new List<Point3d>
                    {
                        dbPoint.Position
                    },
                    Anchors = new List<Point3d>
                    {
                        dbPoint.Position
                    }
                };
            }

            if (entity is not Curve curve)
                return null;

            Shape shape = new()
            {
                Id = entity.ObjectId,
                Entity = entity,
                Type = entity.GetType().Name,
                Closed = IsClosed(entity)
            };

            try
            {
                double totalLength =
                    curve.GetDistanceAtParameter(curve.EndParam);

                shape.Length = Math.Abs(totalLength);

                if (shape.Length <= Tol)
                    return null;

                int count = shape.Closed
                    ? Samples
                    : Samples + 1;

                for (int i = 0; i < count; i++)
                {
                    double distance =
                        shape.Length * i / Samples;

                    Point3d point;

                    if (i == 0)
                    {
                        point = curve.StartPoint;
                    }
                    else if (!shape.Closed && i == Samples)
                    {
                        point = curve.EndPoint;
                    }
                    else
                    {
                        point = curve.GetPointAtDist(distance);
                    }

                    shape.Points.Add(point);
                }

                // Use meaningful geometric features as anchors.
                // Verification still uses all sampled points.
                switch (entity)
                {
                    case Line line:
                        shape.Anchors.Add(line.StartPoint);
                        shape.Anchors.Add(line.EndPoint);
                        break;

                    case Circle circle:
                        shape.Anchors.Add(circle.Center);
                        break;

                    case Arc arc:
                        shape.Anchors.Add(arc.Center);
                        shape.Anchors.Add(arc.StartPoint);
                        shape.Anchors.Add(arc.EndPoint);
                        break;

                    case Polyline polyline:
                        for (int i = 0;
                             i < polyline.NumberOfVertices;
                             i++)
                        {
                            shape.Anchors.Add(
                                polyline.GetPoint3dAt(i));
                        }
                        break;

                    default:
                        shape.Anchors.Add(shape.Points[0]);
                        shape.Anchors.Add(
                            shape.Points[shape.Points.Count / 2]);

                        if (!shape.Closed)
                        {
                            shape.Anchors.Add(
                                shape.Points[shape.Points.Count - 1]);
                        }
                        break;
                }

                return shape;
            }
            catch (AcadException)
            {
                return null;
            }
        }

        private static bool Compatible(
            Shape reference,
            Shape candidate)
        {
            return reference.Type == candidate.Type &&
                   reference.Closed == candidate.Closed &&
                   Near(reference.Length, candidate.Length) &&
                   reference.Points.Count == candidate.Points.Count;
        }

        private static bool ComparePolyline(
            Polyline reference,
            Polyline candidate,
            Point3d origin,
            Point3d target,
            double rotation,
            bool mirror)
        {
            int n = reference.NumberOfVertices;

            if (n != candidate.NumberOfVertices ||
                reference.Closed != candidate.Closed)
                return false;

            if (n < 2)
                return false;

            int shifts = reference.Closed ? n : 1;

            for (int reverse = 0; reverse < 2; reverse++)
            {
                for (int shift = 0; shift < shifts; shift++)
                {
                    bool matches = true;

                    for (int i = 0; i < n; i++)
                    {
                        int j = reference.Closed
                            ? (reverse == 0
                                ? (i + shift) % n
                                : (shift - i + n * 2) % n)
                            : (reverse == 0 ? i : n - 1 - i);

                        Point3d transformed = Transform(
                            reference.GetPoint3dAt(i),
                            origin,
                            target,
                            rotation,
                            mirror);

                        if (!SamePoint(
                            transformed,
                            candidate.GetPoint3dAt(j)))
                        {
                            matches = false;
                            break;
                        }

                        // Compare curved-segment bulges.
                        if (i < n - 1 || reference.Closed)
                        {
                            int refSegment = reverse == 0
                                ? i
                                : (i - 1 + n) % n;

                            int candidateSegment = reverse == 0
                                ? j
                                : (j - 1 + n) % n;

                            double expectedBulge =
                                reference.GetBulgeAt(refSegment);

                            // Reflection or reversed traversal flips bulge sign.
                            if (mirror ^ (reverse == 1))
                                expectedBulge = -expectedBulge;

                            if (!Near(
                                expectedBulge,
                                candidate.GetBulgeAt(candidateSegment)))
                            {
                                matches = false;
                                break;
                            }
                        }
                    }

                    if (matches)
                        return true;
                }
            }

            return false;
        }

        private static bool CompareComplexCurve(
            Shape reference,
            Shape candidate,
            Point3d origin,
            Point3d target,
            double rotation,
            bool mirror)
        {
            if (reference.Type != candidate.Type ||
                reference.Closed != candidate.Closed)
                return false;

            if (!Near(reference.Length, candidate.Length))
                return false;

            if (reference.Points.Count != candidate.Points.Count)
                return false;

            int n = reference.Points.Count;

            if (n < 2)
                return false;

            int shifts = reference.Closed ? n : 1;

            for (int reverse = 0; reverse < 2; reverse++)
            {
                for (int shift = 0; shift < shifts; shift++)
                {
                    bool equal = true;

                    for (int i = 0; i < n; i++)
                    {
                        int j;

                        if (reference.Closed)
                        {
                            j = reverse == 0
                                ? (i + shift) % n
                                : (shift - i + n * 2) % n;
                        }
                        else
                        {
                            j = reverse == 0
                                ? i
                                : n - 1 - i;
                        }

                        Point3d transformed = Transform(
                            reference.Points[i],
                            origin,
                            target,
                            rotation,
                            mirror);

                        if (!SamePoint(
                            transformed,
                            candidate.Points[j]))
                        {
                            equal = false;
                            break;
                        }
                    }

                    if (equal)
                        return true;
                }
            }

            return false;
        }
        private static bool CompareShape(
            Shape reference,
            Shape candidate,
            Point3d origin,
            Point3d target,
            double rotation,
            bool mirror)
        {
            if (reference.Entity is Polyline2d ||
                reference.Entity is Polyline3d ||
                reference.Entity is Spline ||
                reference.Entity is Ellipse)
            {
                return CompareComplexCurve(
                    reference,
                    candidate,
                    origin,
                    target,
                    rotation,
                    mirror);
            }
            if (reference.Entity is Polyline refPolyline &&
                candidate.Entity is Polyline candidatePolyline)
            {
                return ComparePolyline(
                    refPolyline,
                    candidatePolyline,
                    origin,
                    target,
                    rotation,
                    mirror);
            }
            if (!Compatible(reference, candidate))
                return false;

            int n = reference.Points.Count;

            // DBPoint comparison.
            if (reference.Type == nameof(DBPoint))
            {
                return SamePoint(
                    Transform(
                        reference.Points[0],
                        origin,
                        target,
                        rotation,
                        mirror),
                    candidate.Points[0]);
            }

            int shifts = reference.Closed ? n : 1;

            for (int direction = 0; direction < 2; direction++)
            {
                for (int shift = 0; shift < shifts; shift++)
                {
                    bool equal = true;

                    for (int i = 0; i < n; i++)
                    {
                        int j;

                        if (reference.Closed)
                        {
                            j = direction == 0
                                ? (i + shift) % n
                                : (shift - i + n * 2) % n;
                        }
                        else
                        {
                            j = direction == 0
                                ? i
                                : n - 1 - i;
                        }

                        Point3d transformed = Transform(
                            reference.Points[i],
                            origin,
                            target,
                            rotation,
                            mirror);

                        if (!SamePoint(
                            transformed,
                            candidate.Points[j]))
                        {
                            equal = false;
                            break;
                        }
                    }

                    if (equal)
                        return true;
                }
            }

            return false;
        }

        private static long Cell(double coordinate)
        {
            return (long)Math.Floor(coordinate / CellSize);
        }

        private static string SpatialKey(
            string type,
            Point3d point)
        {
            return $"{type}|{Cell(point.X)}|{Cell(point.Y)}|{Cell(point.Z)}";
        }

        private static Dictionary<string, List<Shape>>
            BuildSpatialIndex(List<Shape> shapes)
        {
            Dictionary<string, List<Shape>> index = new();

            foreach (Shape shape in shapes)
            {
                // Include sampled points to support closed curves
                // whose start parameters differ.
                foreach (Point3d point in shape.Points)
                {
                    string key = SpatialKey(shape.Type, point);

                    if (!index.TryGetValue(key, out var list))
                    {
                        list = new List<Shape>();
                        index[key] = list;
                    }

                    list.Add(shape);
                }

                foreach (Point3d point in shape.Anchors)
                {
                    string key = SpatialKey(shape.Type, point);

                    if (!index.TryGetValue(key, out var list))
                    {
                        list = new List<Shape>();
                        index[key] = list;
                    }

                    list.Add(shape);
                }
            }

            return index;
        }

        private static List<Shape> NearbyShapes(
            Dictionary<string, List<Shape>> index,
            string type,
            Point3d point)
        {
            HashSet<ObjectId> seen = new();
            List<Shape> result = new();

            long cx = Cell(point.X);
            long cy = Cell(point.Y);
            long cz = Cell(point.Z);

            for (long x = cx - 1; x <= cx + 1; x++)
            {
                for (long y = cy - 1; y <= cy + 1; y++)
                {
                    for (long z = cz - 1; z <= cz + 1; z++)
                    {
                        string key = $"{type}|{x}|{y}|{z}";

                        if (!index.TryGetValue(key, out var group))
                            continue;

                        foreach (Shape shape in group)
                        {
                            if (seen.Add(shape.Id))
                                result.Add(shape);
                        }
                    }
                }
            }

            return result;
        }

        private static string GroupKey(
            IEnumerable<ObjectId> ids)
        {
            return string.Join(
                "|",
                ids.Select(id => id.Handle.ToString())
                   .OrderBy(s => s));
        }

        private static bool FindCompleteMatch(
            List<Shape> references,
            Dictionary<string, List<Shape>> spatialIndex,
            Point3d origin,
            Point3d target,
            double rotation,
            bool mirror,
            out HashSet<ObjectId> matchedIds)
        {
            HashSet<ObjectId> usedIds = new();
            matchedIds = usedIds;

            // Try the most constrained entities first.
            List<Shape> ordered = references
                .OrderByDescending(r => r.Length)
                .ToList();

            return MatchNext(0);

            bool MatchNext(int index)
            {
                if (index == ordered.Count)
                    return true;

                Shape reference = ordered[index];

                Point3d expected = Transform(
                    reference.Points[0],
                    origin,
                    target,
                    rotation,
                    mirror);

                List<Shape> nearby = NearbyShapes(
                    spatialIndex,
                    reference.Type,
                    expected);

                foreach (Shape candidate in nearby)
                {
                    if (usedIds.Contains(candidate.Id))
                        continue;

                    if (!CompareShape(
                        reference,
                        candidate,
                        origin,
                        target,
                        rotation,
                        mirror))
                    {
                        continue;
                    }

                    usedIds.Add(candidate.Id);

                    if (MatchNext(index + 1))
                        return true;

                    usedIds.Remove(candidate.Id);
                }

                return false;
            }
        }

        [CommandMethod("AUTOBLOCK")]
        public void AutoBlockCommand()
        {
            Document? doc =
                Application.DocumentManager.MdiActiveDocument;

            if (doc == null)
                return;

            Editor ed = doc.Editor;
            Database db = doc.Database;

            PromptSelectionOptions options = new();
            options.MessageForAdding =
                "\nSelect reference geometry: ";

            PromptSelectionResult selection =
                ed.GetSelection(options);

            if (selection.Status != PromptStatus.OK)
                return;

            ObjectId[] referenceIds =
                selection.Value.GetObjectIds();

            if (referenceIds.Length == 0)
                return;

            Stopwatch timer = Stopwatch.StartNew();

            using Transaction tr =
                db.TransactionManager.StartTransaction();

            BlockTable bt =
                (BlockTable)tr.GetObject(
                    db.BlockTableId,
                    OpenMode.ForRead);

            BlockTableRecord ms =
                (BlockTableRecord)tr.GetObject(
                    bt[BlockTableRecord.ModelSpace],
                    OpenMode.ForRead);

            List<Shape> references = new();

            foreach (ObjectId id in referenceIds)
            {
                if (tr.GetObject(id, OpenMode.ForRead)
                    is not Entity entity)
                {
                    return;
                }

                if (entity.OwnerId != ms.ObjectId)
                {
                    ed.WriteMessage(
                        "\nSelect Model Space geometry only.");
                    return;
                }

                Shape? shape = ReadShape(entity);

                if (shape == null)
                {
                    ed.WriteMessage(
                        $"\nUnsupported or unreadable: {entity.GetType().Name}");
                    return;
                }

                references.Add(shape);
            }

            List<Shape> candidates = new();

            foreach (ObjectId id in ms)
            {
                if (tr.GetObject(id, OpenMode.ForRead)
                    is not Entity entity)
                    continue;

                Shape? shape = ReadShape(entity);

                if (shape != null)
                    candidates.Add(shape);
            }

            Dictionary<string, List<Shape>> spatialIndex =
                BuildSpatialIndex(candidates);

            // Build a lightweight type/length index.
            Dictionary<string, List<Shape>> typeIndex =
                candidates
                    .GroupBy(s => s.Type)
                    .ToDictionary(
                        g => g.Key,
                        g => g.ToList());

            // Choose the rarest reference entity type as anchor.
            Shape anchor = references
                .OrderBy(r =>
                    typeIndex.TryGetValue(r.Type, out var group)
                        ? group.Count(c => Compatible(r, c))
                        : int.MaxValue)
                .First();

            List<Shape> anchorCandidates =
                typeIndex.TryGetValue(anchor.Type, out var possible)
                    ? possible.Where(c => Compatible(anchor, c)).ToList()
                    : new List<Shape>();

            // Choose a second reference feature that is
            // separated from the first anchor point.
            Point3d origin = anchor.Anchors[0];

            List<Feature> referenceFeatures = references
                .SelectMany(r =>
                    r.Anchors.Select((p, i) => new Feature
                    {
                        Shape = r,
                        Point = p,
                        Index = i
                    }))
                .ToList();

            // Candidate matches shared by single-circle and general matching.
            List<Match> matches = new();
            HashSet<string> seenGroups = new();

            // SPECIAL CASE: Exactly one CIRCLE selected.
            if (references.Count == 1 &&
                references[0].Entity is Circle referenceCircle)
            {
                // Use the circle center as the block insertion base point.
                origin = referenceCircle.Center;

                foreach (Shape candidate in candidates)
                {
                    if (candidate.Entity is not Circle circle)
                        continue;

                    if (Math.Abs(circle.Radius - referenceCircle.Radius) > Tol)
                        continue;

                    HashSet<ObjectId> ids = new()
        {
            candidate.Id
        };

                    string key = GroupKey(ids);

                    if (seenGroups.Add(key))
                    {
                        matches.Add(new Match
                        {
                            Ids = ids,
                            Position = circle.Center,
                            ReferenceOrigin = referenceCircle.Center,
                            Rotation = 0.0,
                            Mirrored = false
                        });
                    }
                }
            }
            else
            {
                // GENERAL CASE: Generate rotations from actual geometric edges.

                // Extract usable directed edges without modifying the drawing.
                List<(Point3d Start, Point3d End)> GetEdges(Shape shape)
                {
                    List<(Point3d Start, Point3d End)> edges = new();

                    switch (shape.Entity)
                    {
                        case Line line:
                            edges.Add((line.StartPoint, line.EndPoint));
                            break;

                        case Polyline polyline:
                            {
                                int n = polyline.NumberOfVertices;
                                int count = polyline.Closed ? n : n - 1;

                                for (int i = 0; i < count; i++)
                                {
                                    int next = (i + 1) % n;

                                    Point3d a = polyline.GetPoint3dAt(i);
                                    Point3d b = polyline.GetPoint3dAt(next);

                                    if (DistanceXY(a, b) > Tol)
                                        edges.Add((a, b));
                                }

                                break;
                            }

                        case Arc arc:
                            edges.Add((arc.StartPoint, arc.EndPoint));
                            break;

                        case Circle:
                            // A circle alone has no unique direction.
                            break;

                        case DBPoint:
                            // A point alone has no unique direction.
                            break;

                        default:
                            {
                                // Fallback for splines, ellipses and older polylines.
                                // Use sampled points to estimate candidate orientation.
                                if (shape.Points.Count >= 2)
                                {
                                    for (int i = 0; i < shape.Points.Count - 1; i++)
                                    {
                                        Point3d a = shape.Points[i];
                                        Point3d b = shape.Points[i + 1];

                                        if (DistanceXY(a, b) > Tol)
                                            edges.Add((a, b));
                                    }

                                    if (shape.Closed)
                                    {
                                        Point3d a = shape.Points[^1];
                                        Point3d b = shape.Points[0];

                                        if (DistanceXY(a, b) > Tol)
                                            edges.Add((a, b));
                                    }
                                }

                                break;
                            }
                    }

                    return edges;
                }

                // Choose a reference entity with usable edges.
                // Prefer the entity having fewer compatible candidates.
                Shape? edgeAnchor = references
                    .Where(r => GetEdges(r).Count > 0)
                    .OrderBy(r =>
                        typeIndex.TryGetValue(r.Type, out var group)
                            ? group.Count(c => Compatible(r, c))
                            : int.MaxValue)
                    .FirstOrDefault();

                if (edgeAnchor == null)
                {
                    ed.WriteMessage(
                        "\nNo directional geometry available for rotation matching.");
                    return;
                }

                List<(Point3d Start, Point3d End)> referenceEdges =
                    GetEdges(edgeAnchor);

                if (!typeIndex.TryGetValue(
                    edgeAnchor.Type,
                    out var compatibleShapes))
                {
                    ed.WriteMessage("\nNo compatible candidate entities.");
                    return;
                }

                List<Shape> edgeCandidates = compatibleShapes
                    .Where(c => Compatible(edgeAnchor, c))
                    .ToList();

                // Track transformations already examined.
                HashSet<string> testedTransforms = new();

                foreach (var referenceEdge in referenceEdges)
                {
                    double referenceLength = DistanceXY(
                        referenceEdge.Start,
                        referenceEdge.End);

                    if (referenceLength <= Tol)
                        continue;

                    foreach (Shape candidateShape in edgeCandidates)
                    {
                        List<(Point3d Start, Point3d End)> candidateEdges =
                            GetEdges(candidateShape);

                        foreach (var candidateEdge in candidateEdges)
                        {
                            double candidateLength = DistanceXY(
                                candidateEdge.Start,
                                candidateEdge.End);

                            // Scaling is not permitted.
                            if (Math.Abs(referenceLength - candidateLength) > Tol)
                                continue;

                            // Test both endpoint directions.
                            foreach (bool reverse in new[] { false, true })
                            {
                                Point3d candidateStart = reverse
                                    ? candidateEdge.End
                                    : candidateEdge.Start;

                                Point3d candidateEnd = reverse
                                    ? candidateEdge.Start
                                    : candidateEdge.End;

                                // Test rotation and reflection.
                                foreach (bool mirror in new[] { false, true })
                                {
                                    double rotation = RotationBetween(
                                        referenceEdge.Start,
                                        referenceEdge.End,
                                        candidateStart,
                                        candidateEnd,
                                        mirror);

                                    // Quantized key avoids repeating effectively
                                    // identical candidate transformations.
                                    string transformKey =
                                        $"{Math.Round(referenceEdge.Start.X / Tol)}|" +
                                        $"{Math.Round(referenceEdge.Start.Y / Tol)}|" +
                                        $"{Math.Round(candidateStart.X / Tol)}|" +
                                        $"{Math.Round(candidateStart.Y / Tol)}|" +
                                        $"{Math.Round(rotation, 8)}|{mirror}";

                                    if (!testedTransforms.Add(transformKey))
                                        continue;

                                    // Verify the complete reference symbol.
                                    if (!FindCompleteMatch(
                                        references,
                                        spatialIndex,
                                        referenceEdge.Start,
                                        candidateStart,
                                        rotation,
                                        mirror,
                                        out HashSet<ObjectId> ids))
                                    {
                                        continue;
                                    }

                                    string key = GroupKey(ids);

                                    if (seenGroups.Add(key))
                                    {
                                        matches.Add(new Match
                                        {
                                            Ids = ids,
                                            Position = candidateStart,
                                            ReferenceOrigin = referenceEdge.Start,
                                            Rotation = rotation,
                                            Mirrored = mirror
                                        });
                                    }
                                }
                            }
                        }
                    }
                }

                // The block definition must use the same reference origin
                // as the accepted transformations.
                // This is finalized below for the reference instance.
                if (matches.Count > 0)
                {
                    // See Step 2 for the required origin handling.
                }
            }

            // Normalize all matches to one common block-definition origin.
            Point3d commonOrigin = origin;

            foreach (Match match in matches)
            {
                Point3d normalizedPosition = Transform(
                    commonOrigin,
                    match.ReferenceOrigin,
                    match.Position,
                    match.Rotation,
                    match.Mirrored);

                match.Position = normalizedPosition;
                match.ReferenceOrigin = commonOrigin;
            }

            origin = commonOrigin;
            // Prefer the original reference instance.
            string referenceKey = GroupKey(referenceIds);

            matches = matches
                .OrderByDescending(
                    m => GroupKey(m.Ids) == referenceKey)
                .ThenBy(m => GroupKey(m.Ids))
                .ToList();

            HashSet<ObjectId> occupied = new();
            List<Match> accepted = new();

            foreach (Match match in matches)
            {
                if (match.Ids.Any(occupied.Contains))
                    continue;

                accepted.Add(match);

                foreach (ObjectId id in match.Ids)
                    occupied.Add(id);
            }

            timer.Stop();

            ed.WriteMessage(
                $"\nMatching instances found: {accepted.Count}");

            ed.WriteMessage(
                $"\nRecognition time: {timer.Elapsed.TotalSeconds:F2} seconds");

            if (accepted.Count == 0)
                return;

            // Highlight matches for review.
            ObjectId[] highlighted = accepted
                .SelectMany(m => m.Ids)
                .Distinct()
                .ToArray();

            ed.SetImpliedSelection(highlighted);

            PromptKeywordOptions confirm =
                new PromptKeywordOptions(
                    "\nConvert detected matches to blocks?");

            confirm.Keywords.Add("Yes");
            confirm.Keywords.Add("No");
            confirm.Keywords.Default = "No";
            confirm.AllowNone = true;

            PromptResult answer = ed.GetKeywords(confirm);

            if (answer.Status != PromptStatus.OK ||
                answer.StringResult != "Yes")
            {
                ed.WriteMessage("\nConversion cancelled.");
                return;
            }

            PromptStringOptions nameOptions =
                new PromptStringOptions("\nEnter block name: ");

            nameOptions.AllowSpaces = true;

            PromptResult nameResult =
                ed.GetString(nameOptions);

            if (nameResult.Status != PromptStatus.OK)
                return;

            string blockName =
                nameResult.StringResult.Trim();

            if (string.IsNullOrWhiteSpace(blockName))
            {
                ed.WriteMessage("\nBlock name cannot be empty.");
                return;
            }

            try
            {
                SymbolUtilityServices.ValidateSymbolName(
                    blockName,
                    false);
            }
            catch (AcadException)
            {
                ed.WriteMessage("\nInvalid block name.");
                return;
            }

            if (bt.Has(blockName))
            {
                ed.WriteMessage(
                    "\nA block with this name already exists.");
                return;
            }

            // Create one block definition.
            bt.UpgradeOpen();

            BlockTableRecord definition = new()
            {
                Name = blockName,
                Origin = Point3d.Origin
            };

            bt.Add(definition);
            tr.AddNewlyCreatedDBObject(definition, true);

            Matrix3d displacement =
                Matrix3d.Displacement(
                    Point3d.Origin - origin);

            foreach (Shape shape in references)
            {
                Entity clone = (Entity)shape.Entity.Clone();

                clone.TransformBy(displacement);

                definition.AppendEntity(clone);
                tr.AddNewlyCreatedDBObject(clone, true);
            }

            ms.UpgradeOpen();

            foreach (Match match in accepted)
            {
                BlockReference blockRef = new(
                    match.Position,
                    definition.ObjectId);

                blockRef.Rotation = match.Rotation;

                if (match.Mirrored)
                {
                    blockRef.ScaleFactors =
                        new Scale3d(1, -1, 1);
                }

                ms.AppendEntity(blockRef);
                tr.AddNewlyCreatedDBObject(blockRef, true);

                foreach (ObjectId id in match.Ids)
                {
                    Entity entity =
                        (Entity)tr.GetObject(
                            id,
                            OpenMode.ForWrite);

                    entity.Erase();
                }
            }

            tr.Commit();

            ed.WriteMessage(
                $"\nBlock created: {blockName}");

            ed.WriteMessage(
                $"\nConverted instances: {accepted.Count}");
        }
    }
}