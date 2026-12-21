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

        private static bool CompareShape(
            Shape reference,
            Shape candidate,
            Point3d origin,
            Point3d target,
            double rotation,
            bool mirror)
        {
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
                            Rotation = 0.0,
                            Mirrored = false
                        });
                    }
                }
            }
            else
            {
                // GENERAL CASE: Mixed geometry with rotation/mirroring.
                Feature? secondFeature = referenceFeatures
                    .Where(f => DistanceXY(origin, f.Point) > Tol)
                    .OrderByDescending(f => DistanceXY(origin, f.Point))
                    .FirstOrDefault();

                if (secondFeature == null)
                {
                    ed.WriteMessage(
                        "\nCannot establish rotation from this selection.");
                    return;
                }

                double baseline = DistanceXY(
                    origin,
                    secondFeature.Point);

                double referenceAngle = Angle(
                    origin,
                    secondFeature.Point);

                foreach (Shape candidateAnchor in anchorCandidates)
                {
                    foreach (Point3d candidateOrigin in candidateAnchor.Anchors)
                    {
                        if (!typeIndex.TryGetValue(
                            secondFeature.Shape.Type,
                            out var secondShapes))
                        {
                            continue;
                        }

                        foreach (Shape secondShape in secondShapes)
                        {
                            if (!Compatible(
                                secondFeature.Shape,
                                secondShape))
                            {
                                continue;
                            }

                            foreach (Point3d candidateSecond in secondShape.Anchors)
                            {
                                if (!Near(
                                    DistanceXY(candidateOrigin, candidateSecond),
                                    baseline))
                                {
                                    continue;
                                }

                                double candidateAngle = Angle(
                                    candidateOrigin,
                                    candidateSecond);

                                foreach (bool mirror in new[] { false, true })
                                {
                                    double rotation = Normalize(
                                        candidateAngle -
                                        (mirror
                                            ? -referenceAngle
                                            : referenceAngle));

                                    if (!FindCompleteMatch(
                                        references,
                                        spatialIndex,
                                        origin,
                                        candidateOrigin,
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
                                            Position = candidateOrigin,
                                            Rotation = rotation,
                                            Mirrored = mirror
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
            }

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