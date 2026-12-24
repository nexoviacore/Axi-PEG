using System.Data;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.FormRuntime;
using AxPeg.Services.Storage;
using AxStructDef.Models;
using Moq;
using Xunit;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Tests
{
    /// <summary>The calling sequence of GenMap on save; the mapping itself is ARM's.</summary>
    public class ArmGenMapPosterTests
    {
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly List<string> _sql = new();
        private readonly List<string> _log = new();

        /// <summary>Existing target ids by "table|sourceid|mapname".</summary>
        private readonly Dictionary<string, long[]> _targets = new();

        private readonly Dictionary<string, TGenMap[]> _targetMaps = new();
        private readonly HashSet<double> _cancelled = new();
        private readonly Dictionary<double, double[]> _gridRowsOfTarget = new();
        private string? _postError;
        private string? _deleteError;
        private int _records = 1;
        private GenMapPairing? _pairing;

        public ArmGenMapPosterTests()
        {
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).Returns((string sql) =>
            {
                _sql.Add(sql);
                var table = new DataTable();
                table.Columns.Add("id", typeof(long));
                foreach (var pair in _targets)
                {
                    string[] key = pair.Key.Split('|');
                    if (sql.Contains($" from {key[0]} where sourceid = {key[1]} and mapname = '{key[2]}'"))
                    {
                        foreach (long id in pair.Value)
                        {
                            table.Rows.Add(id);
                        }
                    }
                }

                return Task.FromResult<DataTable?>(table)!;
            });
        }

        private sealed class FakeTarget : IGenMapTarget
        {
            private readonly ArmGenMapPosterTests _test;
            private readonly string _transId;
            private double _loaded;

            public FakeTarget(ArmGenMapPosterTests test, string transId)
            {
                _test = test;
                _transId = transId;
            }

            public string PrimaryTable => _transId;
            public string PrimaryKey => _transId + "id";
            public IReadOnlyList<TGenMap> GenMaps =>
                _test._targetMaps.TryGetValue(_transId, out TGenMap[]? maps) ? maps : Array.Empty<TGenMap>();
            public bool Cancelled => _test._cancelled.Contains(_loaded);

            public Task LoadDataAsync(double recordId)
            {
                _loaded = recordId;
                return Task.CompletedTask;
            }

            public GenMapPairing? PairTargets(TGenMap map, IReadOnlyList<double> existing) => _test._pairing;

            public Task<ArmStructDef.GenMapBuffer> PostGenMapAsync(TGenMap map, GenMapPost post)
            {
                if (_test._postError != null)
                {
                    throw new InvalidOperationException(_test._postError);
                }

                _test._log.Add($"post {_transId} src={post.SourceId} row={post.SourceRow} n={post.RecordNo} "
                    + (post.IsUpdate ? $"update={_loaded}" : "create"));
                if (post.Mapped != null)
                {
                    return Task.FromResult(post.Mapped);
                }

                var buffer = new ArmStructDef.GenMapBuffer();
                for (int row = 1; row <= _test._records; row++)
                {
                    buffer.Ops.Add(new ArmStructDef.GenMapOp { RowNo = row });
                }

                return Task.FromResult(buffer);
            }

            public async Task PostOwnGenMapsAsync(GenMapContext context)
            {
                // The saved target as a source, with a record id of its own.
                await _test.Poster().PostAsync(GenMaps, Source(_transId, 100 + _test._log.Count), context);
            }

            public GenMapSource AsSource()
            {
                double[] rows = _test._gridRowsOfTarget.TryGetValue(_loaded, out double[]? ids) ? ids : Array.Empty<double>();
                return new GenMapSource(_transId, _loaded, _loaded, dc => dc == "dc2",
                    _ => rows.Select(id => new GenMapSourceRow(id, true, false)).ToList(),
                    (_, _) => string.Empty, (_, _) => string.Empty);
            }

            public Task DeleteAsync()
            {
                if (_test._deleteError != null)
                {
                    throw new FormDataStoreException(_test._deleteError);
                }

                _test._log.Add($"delete {_transId} {_loaded}");
                return Task.CompletedTask;
            }
        }

        private ArmGenMapPoster Poster() =>
            new(_db.Object, map => Task.FromResult<IGenMapTarget>(new FakeTarget(this, map.TargetTransId)));

        private static TGenMap Map(string controlField = "active", string name = "m", string target = "tgt", string dc = "dc1") =>
            new() { Name = name, TargetTransId = target, TargetCaption = "Target", SourceDC = dc, GenControlField = controlField };

        private static GenMapSourceRow Row(double id, bool existed = false, bool deleted = false) => new(id, existed, deleted);

        /// <summary>A source "src"; value and old take the field's row.</summary>
        private static GenMapSource Source(string transId, double recordId, bool? grid = false,
            GenMapSourceRow[]? rows = null, Func<int, string>? value = null, Func<int, string>? old = null) =>
            new(transId, recordId, recordId, _ => grid,
                _ => rows ?? new[] { Row(recordId) },
                (_, row) => value?.Invoke(row) ?? "T",
                (_, row) => old?.Invoke(row) ?? string.Empty);

        private Task Post(GenMapSource source, params TGenMap[] maps) =>
            Poster().PostAsync(maps.Length > 0 ? maps : new[] { Map() }, source);

        [Theory]
        [InlineData("T")]
        [InlineData("t")]
        public async Task ControlFieldTrue_CreatesTheTarget(string value)
        {
            await Post(Source("src", 42, value: _ => value));

            Assert.Equal("post tgt src=42 row=1 n=1 create", Assert.Single(_log));
        }

        [Theory]
        [InlineData("F")]
        [InlineData("")]
        [InlineData("true")]
        public async Task ControlFieldNotTrue_PostsNothing(string value)
        {
            await Post(Source("src", 42, value: _ => value));

            Assert.Empty(_log);
            Assert.Empty(_sql);
        }

        [Fact]
        public async Task NoControlField_Posts()
        {
            await Post(Source("src", 42, value: _ => ""), Map(string.Empty));

            Assert.Single(_log);
        }

        [Theory]
        [InlineData(false, false, true)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        public void AmendmentOrCancelledSave_IsNotPosted(bool amended, bool cancelled, bool expected) =>
            Assert.Equal(expected, ArmGenMapPoster.ShouldPost(amended, cancelled));

        [Fact]
        public async Task UnknownSourceDc_IsSkipped()
        {
            await Post(Source("src", 42, grid: null));

            Assert.Empty(_log);
        }

        [Fact]
        public async Task ExistingTarget_IsLookedUpQuotedAndUpdated()
        {
            _targets["tgt|42|o''map"] = new long[] { 7 };

            await Post(Source("src", 42, rows: new[] { Row(42, existed: true) }), Map(name: "o'map"));

            Assert.Equal("select tgtid from tgt where sourceid = 42 and mapname = 'o''map' order by tgtid", _sql[0]);
            Assert.Equal("post tgt src=42 row=1 n=1 update=7", Assert.Single(_log));
        }

        [Fact]
        public async Task TargetFailure_Propagates_AndStopsLaterRowsAndMaps()
        {
            _postError = "Validation Fail";

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Post(Source("src", 42, grid: true, rows: new[] { Row(1), Row(2) }), Map(), Map(name: "m2")));

            Assert.Equal("Validation Fail", error.Message);
            Assert.Single(_sql);
        }

        [Fact]
        public async Task UnknownSourceRecordId_Fails()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Post(Source("src", 0)));

            Assert.Empty(_log);
        }

        [Fact]
        public async Task GridSource_PostsEachRowWithItsOwnIdAndControlValue()
        {
            _targets["tgt|11|m"] = new long[] { 70 };

            await Post(Source("src", 42, grid: true, rows: new[] { Row(11, true), Row(12), Row(13) },
                value: row => row == 3 ? "F" : "T"));

            Assert.Equal(new[] { "post tgt src=11 row=1 n=1 update=70", "post tgt src=12 row=2 n=1 create" }, _log);
        }

        [Fact]
        public async Task GridSource_EmptyControlFallsBackToRow1()
        {
            await Post(Source("src", 42, grid: true, rows: new[] { Row(11), Row(12) }, value: row => row == 1 ? "T" : ""));

            Assert.Equal(2, _log.Count);
        }

        [Fact]
        public async Task DeletedSourceRow_DeletesItsTargetsOnly()
        {
            _targets["tgt|11|m"] = new long[] { 70, 71 };

            await Post(Source("src", 42, grid: true, rows: new[] { Row(11, existed: true, deleted: true) }));

            Assert.Equal(new[] { "delete tgt 70", "delete tgt 71" }, _log);
            Assert.All(_sql, sql => Assert.Contains("sourceid = 11 and mapname = 'm'", sql));
        }

        [Fact]
        public async Task ControlTurnedOff_DeletesTheTarget_ByTheRow1Fallback()
        {
            _targets["tgt|12|m"] = new long[] { 70 };

            await Post(Source("src", 42, grid: true, rows: new[] { Row(12, existed: true) },
                value: _ => "F", old: row => row == 1 ? "t" : ""));

            Assert.Equal("delete tgt 70", Assert.Single(_log));
        }

        [Theory]
        [InlineData("F", true)]
        [InlineData("", true)]
        [InlineData("T", false)]
        public async Task ControlNeverOn_OrNewRecord_DeletesNothing(string old, bool existed)
        {
            _targets["tgt|42|m"] = new long[] { 70 };

            await Post(Source("src", 42, rows: new[] { Row(42, existed) }, value: _ => "F", old: _ => old));

            Assert.Empty(_log);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task ZeroOrNegativeSourceId_NeverDeletes(double id)
        {
            _targets[$"tgt|{id}|m"] = new long[] { 70 };

            await Post(Source("src", 42, grid: true, rows: new[] { Row(id, true, true) }));
            await Post(Source("src", 42, rows: new[] { Row(id, true) }, value: _ => "F", old: _ => "T"));

            Assert.Empty(_sql);
            Assert.Empty(_log);
        }

        [Fact]
        public async Task SeveralRecords_AreEachPosted_ByPositionOnAGridSource()
        {
            _records = 3;
            _targets["tgt|11|m"] = new long[] { 70, 71 };

            await Post(Source("src", 42, grid: true, rows: new[] { Row(11, true) }));

            Assert.Equal(new[]
            {
                "post tgt src=11 row=1 n=1 update=70",
                "post tgt src=11 row=1 n=2 update=71",
                "post tgt src=11 row=1 n=3 create",
            }, _log);
        }

        [Fact]
        public async Task FewerRecords_DeletesTheSurplus()
        {
            _records = 1;
            _targets["tgt|42|m"] = new long[] { 70, 71, 72 };

            await Post(Source("src", 42, rows: new[] { Row(42, true) }));

            Assert.Equal(new[] { "post tgt src=42 row=1 n=1 update=70", "delete tgt 71", "delete tgt 72" }, _log);
        }

        [Fact]
        public async Task PairedRecords_UseThePairingAndDeleteOnlyItsRemovedTargets()
        {
            _records = 2;
            _targets["tgt|42|m"] = new long[] { 70, 71 };
            _pairing = new GenMapPairing(new double[] { 71, 0 }, new double[] { 70 });

            await Post(Source("src", 42, rows: new[] { Row(42, true) }));

            Assert.Equal(new[]
            {
                "post tgt src=42 row=1 n=1 update=71",
                "post tgt src=42 row=1 n=2 create",
                "delete tgt 70",
            }, _log);
        }

        [Fact]
        public async Task CancelledTarget_IsLeftAlone()
        {
            _targets["tgt|11|m"] = new long[] { 70, 71 };
            _cancelled.Add(70);

            await Post(Source("src", 42, grid: true, rows: new[] { Row(11, true, true) }));

            Assert.Equal("delete tgt 71", Assert.Single(_log));
        }

        [Fact]
        public async Task DeleteControlError_StopsTheSave()
        {
            _targets["tgt|11|m"] = new long[] { 70 };
            _deleteError = "Deleting this document is not allowed.";

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Post(Source("src", 42, grid: true, rows: new[] { Row(11, true, true), Row(12) })));

            Assert.Equal("GenMap m to Target: Deleting this document is not allowed.", error.Message);
            Assert.Empty(_log);
        }

        [Fact]
        public async Task RemovedTarget_LosesItsOwnTargets_EachOnce()
        {
            _targetMaps["tgt"] = new[] { Map(name: "child", target: "sub", dc: "dc2"), Map(name: "back", target: "tgt") };
            _targets["tgt|11|m"] = new long[] { 70 };
            _targets["sub|81|child"] = new long[] { 90 };
            _targets["tgt|70|back"] = new long[] { 70 };
            _gridRowsOfTarget[70] = new double[] { 81 };

            await Post(Source("src", 42, grid: true, rows: new[] { Row(11, true, true) }));

            Assert.Equal(new[] { "delete tgt 70", "delete sub 90" }, _log);
        }

        [Fact]
        public async Task NestedMaps_PostFromTheTarget_AndACycleStops()
        {
            _targetMaps["tgt"] = new[] { Map(name: "next", target: "other") };
            _targetMaps["other"] = new[] { Map(name: "loop", target: "src") };
            _targetMaps["src"] = new[] { Map() };

            await Post(Source("src", 42));

            Assert.Equal(new[] { "post tgt", "post other", "post src" }, _log.Select(l => l[..l.IndexOf(" src=")]));
        }

        [Fact]
        public async Task SelfMap_PostsOnce()
        {
            _targetMaps["src"] = new[] { Map(target: "src") };

            await Post(Source("src", 42), Map(target: "src"));

            Assert.Single(_log);
        }
    }
}
