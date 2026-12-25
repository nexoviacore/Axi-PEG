using System.Data;
using AxParserApp;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.FormRuntime;
using AxStructDef.Models;
using ARMCommon.Helpers;
using ARMCommon.Interface;
using Moq;
using Xunit;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Tests
{
    /// <summary>The GenMap calls on the real ARM StructDef, with small forms built in memory.</summary>
    public class ArmGenMapMappingTests
    {
        private static ArmStructDef Form(string transId, params (string Name, int Dc)[] fields)
        {
            var form = new ArmStructDef { TraceService = new Mock<IARMLogTraceService>().Object };
            form.Struct.TransId = transId;
            form.Frames.Add(new TFrame { FrameNo = 1, TableName = transId, AsGrid = false });
            form.Frames.Add(new TFrame { FrameNo = 2, TableName = transId + "line", AsGrid = true });
            foreach ((string name, int dc) in fields)
            {
                form.Flds.Add(new TField
                {
                    FieldName = name,
                    FrameNo = dc,
                    AsGrid = dc == 2,
                    DataType = "c",
                    Tablename = form.Frames[dc - 1].TableName,
                });
            }

            form.AxParser = new AxParser(new Utils(), form);
            return form;
        }

        private static TGenMap Map(params (string Target, string Source)[] fields) => new()
        {
            Name = "m",
            TargetTransId = "tgt",
            SourceDC = "dc2",
            FieldMappings = fields.Select(f => new GenMapField { TargetField = f.Target, SourceField = f.Source, TargetRow = 0 }).ToList(),
        };

        private static List<GenMapGridRow> Rows(double[] loaded, params (int, double)[] saved) =>
            ArmGenMapMapping.MergeRows(loaded, saved);

        /// <summary>items: the saved value of each store row; loaded rows had "old{record id}".</summary>
        private static void Fill(ArmStructDef source, List<GenMapGridRow> rows, params string[] items) =>
            ArmGenMapMapping.SyncGridFrame(source, 2, rows,
                (field, row) => field == "item" ? (items[row - 1], 0) : null,
                (field, id) => field == "item" ? ($"old{id}", id * 10) : null);

        [Fact]
        public void MergeRows_PutsDeletedRowsBackAtTheirPlaces()
        {
            List<GenMapGridRow> rows = Rows(new double[] { 1, 2, 3 }, (1, 1), (2, 3), (3, 4));

            Assert.Equal(new[]
            {
                new GenMapGridRow(1, true, false, 1),
                new GenMapGridRow(2, true, true, 0),
                new GenMapGridRow(3, true, false, 2),
                new GenMapGridRow(4, false, false, 3),
            }, rows);
        }

        [Fact]
        public void MergeRows_AllDeleted() =>
            Assert.Equal(new[] { true, true }, Rows(new double[] { 1, 2 }).Select(r => r.Deleted));

        [Fact]
        public void SyncGridFrame_GivesEachRowItsValueIdAndAction_AfterAnArmRowDelete()
        {
            ArmStructDef source = Form("src", ("item", 2));
            source.SubmitValue("item", 1, "a");
            source.SubmitValue("item", 2, "b");
            source.DeleteRow(2, 1);

            Fill(source, Rows(new double[] { 1, 2 }, (1, 2), (2, 3)), "b", "c");

            Assert.Equal(3, source.GetRowCount(2));
            Assert.Equal(new[] { "old1", "b", "c" }, Enumerable.Range(1, 3).Select(r => source.GetFieldValue("item", r)));
            Assert.Equal(new[] { "old1", "old2", "c" }, Enumerable.Range(1, 3).Select(r => source.GetOldFieldValue("item", r)));
            Assert.Equal(new long[] { 10, 0, 0 }, Enumerable.Range(1, 3).Select(r => source.GetIDValue("item", r)));
            Assert.Equal(new long[] { 1, 2, 3 }, Enumerable.Range(1, 3).Select(r => source.GetRecordId(2, r)));
            Assert.Equal(new[] { "delete", "edit", "create" }, Enumerable.Range(1, 3).Select(r => source.GetRowAction(2, r)));
        }

        [Fact]
        public void MergeRows_NewRowsFollowTheLoadedOnes() =>
            Assert.Equal(new double[] { 1, 2 }, Rows(new double[] { 1 }, (1, 2)).Select(r => r.RecordId));

        // A non-grid source DC with its control field in a grid, edited: what is posted or deleted.
        private static async Task<(int Posts, int Deletes)> PostWithGridControl(double[] loaded, string[] loadedControl,
            (int Row, double RecordId)[] saved, string[] savedControl)
        {
            ArmStructDef source = Form("src", ("controlfld", 2));
            if (loaded.Length > 0 || saved.Length > 0)
            {
                // As the session leaves it after the accepted deletes: ARM rows removed, then synced.
                for (int row = 1; row <= loaded.Length; row++)
                {
                    source.SubmitValue("controlfld", row, loadedControl[row - 1]);
                }

                for (int row = loaded.Length; row >= 1; row--)
                {
                    if (!saved.Any(s => s.RecordId == loaded[row - 1]))
                    {
                        source.DeleteRow(2, row);
                    }
                }

                ArmGenMapMapping.SyncGridFrame(source, 2, ArmGenMapMapping.MergeRows(loaded, saved),
                    (_, row) => (savedControl[row - 1], 0),
                    (_, id) => (loadedControl[Array.IndexOf(loaded, id)], 0));
            }

            var db = new Mock<IAxPegRepository>();
            var existing = new DataTable();
            existing.Columns.Add("id", typeof(long));
            existing.Rows.Add(70L);
            db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(existing);

            int posts = 0, deletes = 0;
            var target = new Mock<IGenMapTarget>();
            target.SetupGet(t => t.PrimaryTable).Returns("tgt");
            target.SetupGet(t => t.PrimaryKey).Returns("tgtid");
            target.SetupGet(t => t.GenMaps).Returns(Array.Empty<TGenMap>());
            target.Setup(t => t.PostGenMapAsync(It.IsAny<TGenMap>(), It.IsAny<GenMapPost>()))
                .Callback(() => posts++).ReturnsAsync(new ArmStructDef.GenMapBuffer());
            target.Setup(t => t.DeleteAsync()).Callback(() => deletes++).Returns(Task.CompletedTask);

            var map = new TGenMap { Name = "tgenm1", TargetTransId = "tgt", SourceDC = "dc1", GenControlField = "controlfld" };
            await new ArmGenMapPoster(db.Object, _ => Task.FromResult(target.Object)).PostAsync(new[] { map },
                new GenMapSource("src", 42, 42, _ => false,
                    _ => new[] { new GenMapSourceRow(42, true, false) },
                    (field, row) => source.GetFieldValue(field, row),
                    (field, row) => source.GetOldFieldValue(field, row)));
            return (posts, deletes);
        }

        [Fact]
        public async Task ControlInGrid_Row1Deleted_TargetIsUpdatedNotDeleted() =>
            Assert.Equal((1, 0), await PostWithGridControl(new double[] { 1, 2 }, new[] { "T", "F" },
                new[] { (1, 2d) }, new[] { "F" }));

        [Fact]
        public async Task ControlInGrid_TurnedOffOnTheLiveRow_Deletes() =>
            Assert.Equal((0, 1), await PostWithGridControl(new double[] { 1, 2 }, new[] { "T", "T" },
                new[] { (1, 1d), (2, 2d) }, new[] { "F", "T" }));

        [Theory]
        [InlineData("T", 1)]
        [InlineData("F", 0)]
        public async Task ControlInGrid_AllRowsDeleted_ReadsTheLoadedRow1(string loaded, int posts) =>
            Assert.Equal((posts, 0), await PostWithGridControl(new double[] { 1, 2 }, new[] { loaded, "T" },
                Array.Empty<(int, double)>(), Array.Empty<string>()));

        [Fact]
        public async Task ControlInGrid_NeverAnyRows_PostsAndDeletesNothing() =>
            Assert.Equal((0, 0), await PostWithGridControl(Array.Empty<double>(), Array.Empty<string>(),
                Array.Empty<(int, double)>(), Array.Empty<string>()));

        [Fact]
        public void GridToGrid_MapsTheRowsNotDeleted()
        {
            ArmStructDef source = Form("src", ("item", 2));
            Fill(source, Rows(new double[] { 1, 2 }, (1, 2), (2, 3)), "b", "c");
            ArmStructDef target = Form("tgt", ("titem", 2));
            TGenMap map = Map(("titem", "item"));

            var buffer = ArmGenMapMapping.Collect(target, source, map, 2);
            target.ApplyGenMapBuffer(buffer, 1);

            Assert.Equal(1, buffer.RecordCount);
            Assert.Equal(2, target.GetRowCount(2));
            Assert.Equal(new[] { "b", "c" }, new[] { target.GetFieldValue("titem", 1), target.GetFieldValue("titem", 2) });
        }

        [Fact]
        public void GridToNonGrid_FillsOneRecordPerRow()
        {
            ArmStructDef source = Form("src", ("item", 2));
            Fill(source, Rows(Array.Empty<double>(), (1, 1), (2, 2)), "a", "b");
            TGenMap map = Map(("tname", "item"));
            ArmStructDef first = Form("tgt", ("tname", 1));
            ArmStructDef second = Form("tgt", ("tname", 1));

            var buffer = ArmGenMapMapping.Collect(first, source, map, 1);
            first.ApplyGenMapBuffer(buffer, 1);
            second.ApplyGenMapBuffer(buffer, 2);

            Assert.Equal(2, buffer.RecordCount);
            Assert.Equal("a", first.GetFieldValue("tname", 1));
            Assert.Equal("b", second.GetFieldValue("tname", 1));
        }

        [Fact]
        public void PairTargets_KeepsEachSourceRowsTarget_AndRemovesTheDeletedRows()
        {
            // Loaded rows 1,2 had targets 70,71; row 1 is deleted and a row added.
            ArmStructDef source = Form("src", ("item", 2));
            Fill(source, Rows(new double[] { 1, 2 }, (1, 2), (2, 3)), "b", "c");

            GenMapPairing? pairing = ArmGenMapMapping.PairTargets(Form("tgt", ("tname", 1)), source,
                Map(("tname", "item")), new double[] { 70, 71 });

            Assert.NotNull(pairing);
            Assert.Equal(new double[] { 71, 0 }, pairing!.RecordTargetIds);
            Assert.Equal(new double[] { 70 }, pairing.RemovedTargetIds);
        }

        [Fact]
        public void PairTargets_CountMismatch_IsNotPaired()
        {
            ArmStructDef source = Form("src", ("item", 2));
            Fill(source, Rows(new double[] { 1, 2 }, (1, 1), (2, 2)), "a", "b");

            Assert.Null(ArmGenMapMapping.PairTargets(Form("tgt", ("tname", 1)), source, Map(("tname", "item")), new double[] { 70 }));
        }
    }
}
