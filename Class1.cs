using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace AutoBlock
{
    public class Commands
    {
        // Drawing-unit tolerance for comparing coordinates and lengths.
        private const double Tolerance = 0.001;

        private sealed class LineData
        {
            public ObjectId Id { get; init; }
            public Point3d Start { get; init; }
            public Point3d End { get; init; }

            public double Length => Start.DistanceTo(End);
        }

        private sealed class Match
        {
            public HashSet<ObjectId> Ids { get; init; } = new();
            public Point3d InsertionPoint { get; init; }
            public double Rotation { get; init; }
        }

        private static bool SamePoint(Point3d a, Point3d b)
        {
            return a.DistanceTo(b) <= Tolerance;
        }

        private static double Angle(Point3d start, Point3d end)
        {
            return Math.Atan2(
                end.Y - start.Y,
                end.X - start.X);
        }

        private static double NormalizeAngle(double angle)
        {
            double fullCircle = 2.0 * Math.PI;

            angle %= fullCircle;

            if (angle < 0)
                angle += fullCircle;

            return angle;
        }

        private static Point3d TransformPoint(
            Point3d point,
            Point3d referenceBase,
            Point3d insertionPoint,
            double rotation)
        {
            double dx = point.X - referenceBase.X;
            double dy = point.Y - referenceBase.Y;
            double dz = point.Z - referenceBase.Z;

            double cos = Math.Cos(rotation);
            double sin = Math.Sin(rotation);

            return new Point3d(
                insertionPoint.X + dx * cos - dy * sin,
                insertionPoint.Y + dx * sin + dy * cos,
                insertionPoint.Z + dz);
        }

        private static bool SameLine(
            LineData reference,
            LineData candidate,
            Point3d referenceBase,
            Point3d insertionPoint,
            double rotation)
        {
            if (Math.Abs(reference.Length - candidate.Length)
                > Tolerance)
            {
                return false;
            }

            Point3d start = TransformPoint(
                reference.Start,
                referenceBase,
                insertionPoint,
                rotation);

            Point3d end = TransformPoint(
                reference.End,
                referenceBase,
                insertionPoint,
                rotation);

            return
                (SamePoint(start, candidate.Start) &&
                 SamePoint(end, candidate.End))
                ||
                (SamePoint(start, candidate.End) &&
                 SamePoint(end, candidate.Start));
        }

        private static string GroupKey(IEnumerable<ObjectId> ids)
        {
            return string.Join(
                "|",
                ids.Select(id => id.Handle.ToString())
                   .OrderBy(s => s));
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

            // STEP 1: Select reference geometry.
            PromptSelectionOptions options = new();

            options.MessageForAdding =
                "\nSelect reference valve LINE entities: ";

            PromptSelectionResult selection =
                ed.GetSelection(options);

            if (selection.Status != PromptStatus.OK)
                return;

            ObjectId[] referenceIds =
                selection.Value.GetObjectIds();

            if (referenceIds.Length == 0)
                return;

            using (Transaction tr =
                db.TransactionManager.StartTransaction())
            {
                List<LineData> referenceLines = new();

                foreach (ObjectId id in referenceIds)
                {
                    if (tr.GetObject(id, OpenMode.ForRead)
                        is not Line line)
                    {
                        ed.WriteMessage(
                            "\nOnly LINE entities are supported.");
                        return;
                    }

                    if (line.Length <= Tolerance)
                    {
                        ed.WriteMessage(
                            "\nZero-length reference line detected.");
                        return;
                    }

                    referenceLines.Add(new LineData
                    {
                        Id = id,
                        Start = line.StartPoint,
                        End = line.EndPoint
                    });
                }

                // STEP 2: Read Model Space.
                BlockTable bt =
                    (BlockTable)tr.GetObject(
                        db.BlockTableId,
                        OpenMode.ForRead);

                BlockTableRecord ms =
                    (BlockTableRecord)tr.GetObject(
                        bt[BlockTableRecord.ModelSpace],
                        OpenMode.ForRead);

                List<LineData> allLines = new();

                foreach (ObjectId id in ms)
                {
                    if (tr.GetObject(id, OpenMode.ForRead)
                        is Line line)
                    {
                        allLines.Add(new LineData
                        {
                            Id = id,
                            Start = line.StartPoint,
                            End = line.EndPoint
                        });
                    }
                }

                if (referenceLines.Any(r =>
                    !allLines.Any(a => a.Id == r.Id)))
                {
                    ed.WriteMessage(
                        "\nSelect reference geometry from Model Space.");
                    return;
                }

                LineData anchor = referenceLines[0];

                Point3d referenceBase = anchor.Start;

                double referenceAngle =
                    Angle(anchor.Start, anchor.End);

                // STEP 3: Find arbitrary-angle matches.
                List<Match> matches = new();

                HashSet<string> seen = new();

                foreach (LineData candidateAnchor in allLines)
                {
                    if (Math.Abs(
                        anchor.Length - candidateAnchor.Length)
                        > Tolerance)
                    {
                        continue;
                    }

                    // A LINE can be stored in either direction.
                    foreach (bool reverse in new[] { false, true })
                    {
                        Point3d candidateStart = reverse
                            ? candidateAnchor.End
                            : candidateAnchor.Start;

                        Point3d candidateEnd = reverse
                            ? candidateAnchor.Start
                            : candidateAnchor.End;

                        double rotation = NormalizeAngle(
                            Angle(candidateStart, candidateEnd)
                            - referenceAngle);

                        HashSet<ObjectId> used = new();

                        bool matched = true;

                        foreach (LineData reference in referenceLines)
                        {
                            LineData? found =
                                allLines.FirstOrDefault(candidate =>
                                    !used.Contains(candidate.Id) &&
                                    SameLine(
                                        reference,
                                        candidate,
                                        referenceBase,
                                        candidateStart,
                                        rotation));

                            if (found == null)
                            {
                                matched = false;
                                break;
                            }

                            used.Add(found.Id);
                        }

                        if (!matched)
                            continue;

                        string key = GroupKey(used);

                        if (seen.Add(key))
                        {
                            matches.Add(new Match
                            {
                                Ids = used,
                                InsertionPoint = candidateStart,
                                Rotation = rotation
                            });
                        }
                    }
                }

                if (matches.Count == 0)
                {
                    ed.WriteMessage("\nNo matching valves found.");
                    return;
                }

                // STEP 4: Reject overlapping matches.
                // Prefer the reference instance, then other groups.
                string referenceKey = GroupKey(referenceIds);

                matches = matches
                    .OrderByDescending(m =>
                        GroupKey(m.Ids) == referenceKey)
                    .ThenBy(m => GroupKey(m.Ids))
                    .ToList();

                HashSet<ObjectId> occupied = new();

                List<Match> safeMatches = new();

                foreach (Match match in matches)
                {
                    if (match.Ids.Any(occupied.Contains))
                        continue;

                    safeMatches.Add(match);

                    foreach (ObjectId id in match.Ids)
                        occupied.Add(id);
                }

                ed.WriteMessage(
                    $"\nMatching instances: {safeMatches.Count}");

                ed.WriteMessage(
                    "\nSupported: arbitrary XY-plane rotations.");

                ed.WriteMessage(
                    "\nUnsupported: mirroring, scaling, arcs, polylines.");

                // STEP 5: Ask for confirmation.
                PromptKeywordOptions confirm =
                    new PromptKeywordOptions(
                        "\nConvert matching geometry to blocks?");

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

                // STEP 6: Ask for block name.
                PromptStringOptions nameOptions =
                    new PromptStringOptions(
                        "\nEnter block name: ");

                nameOptions.AllowSpaces = true;

                PromptResult nameResult =
                    ed.GetString(nameOptions);

                if (nameResult.Status != PromptStatus.OK)
                    return;

                string blockName =
                    nameResult.StringResult.Trim();

                if (string.IsNullOrWhiteSpace(blockName))
                {
                    ed.WriteMessage(
                        "\nBlock name cannot be empty.");
                    return;
                }

                try
                {
                    SymbolUtilityServices.ValidateSymbolName(
                        blockName,
                        false);
                }
                catch (Autodesk.AutoCAD.Runtime.Exception)
                {
                    ed.WriteMessage(
                        "\nInvalid AutoCAD block name.");
                    return;
                }

                if (bt.Has(blockName))
                {
                    ed.WriteMessage(
                        $"\nBlock '{blockName}' already exists.");
                    return;
                }

                // STEP 7: Create one block definition.
                bt.UpgradeOpen();

                BlockTableRecord definition = new()
                {
                    Name = blockName,
                    Origin = Point3d.Origin
                };

                bt.Add(definition);
                tr.AddNewlyCreatedDBObject(definition, true);

                foreach (LineData reference in referenceLines)
                {
                    Line original =
                        (Line)tr.GetObject(
                            reference.Id,
                            OpenMode.ForRead);

                    Line clone = new Line(
                        new Point3d(
                            reference.Start.X - referenceBase.X,
                            reference.Start.Y - referenceBase.Y,
                            reference.Start.Z - referenceBase.Z),
                        new Point3d(
                            reference.End.X - referenceBase.X,
                            reference.End.Y - referenceBase.Y,
                            reference.End.Z - referenceBase.Z));

                    clone.SetPropertiesFrom(original);

                    definition.AppendEntity(clone);
                    tr.AddNewlyCreatedDBObject(clone, true);
                }

                // STEP 8: Replace matching geometry.
                ms.UpgradeOpen();

                foreach (Match match in safeMatches)
                {
                    BlockReference blockRef = new(
                        match.InsertionPoint,
                        definition.ObjectId);

                    blockRef.Rotation = match.Rotation;

                    ms.AppendEntity(blockRef);

                    tr.AddNewlyCreatedDBObject(
                        blockRef,
                        true);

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
                    $"\nConverted instances: {safeMatches.Count}");

                ed.WriteMessage(
                    "\nAll instances use the same block definition.");
            }
        }
    }
}