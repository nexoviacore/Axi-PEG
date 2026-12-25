using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ARMCommon.Helpers;
using AxParserApp;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.Storage;
using AxValidate;
using Serilog;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>
    /// The Axpert form runtime of the actions (TASBDataObj / TDbCall), built on the ARM
    /// microservice libraries instead of the missing Pascal units:
    /// <list type="bullet">
    /// <item>TStructDef → ARM <c>AxStructDef.StructDef</c> (read from the form definition in the database),</item>
    /// <item>TEval / TProfitEval → ARM <c>AxParserApp.AxParser</c>,</item>
    /// <item>field validation and expressions → ARM <c>AxValidate.Validate</c>,</item>
    /// <item>load and save → the ported TStoreData (<see cref="FormDataStore"/>), on AxPeg's connection.</item>
    /// </list>
    /// The ARM libraries are referenced read-only; nothing in them is changed.
    /// </summary>
    public sealed class ArmFormRuntime : IPegFormRuntime
    {
        private readonly ArmAxpertRuntime _arm;
        private readonly IAxPegRepository _db;
        private readonly IAxRuntime _runtime;
        private readonly Dictionary<string, PegStructInfo> _structCache = new(StringComparer.OrdinalIgnoreCase);

        public ArmFormRuntime(ArmAxpertRuntime arm, IAxPegRepository db, IAxRuntime runtime)
        {
            _arm = arm;
            _db = db;
            _runtime = runtime;
        }

        public async Task<PegStructInfo> LoadStructAsync(PegActionsContext ctx, string transId)
        {
            if (_structCache.TryGetValue(transId, out PegStructInfo? cached))
            {
                return cached;
            }

            Utils utils = await _arm.GetUtilsAsync(ctx);
            using ArmStructDef arm = await LoadArmStructDefAsync(utils, transId);
            PegStructInfo info = ArmStructDefMapper.ToStructInfo(arm, transId);
            _structCache[transId] = info;
            return info;
        }

        public async Task<IPegFormSession> CreateSessionAsync(PegActionsContext ctx, string transId) =>
            await CreateArmSessionAsync(ctx, transId);

        private async Task<ArmFormSession> CreateArmSessionAsync(PegActionsContext ctx, string transId)
        {
            Utils utils = await _arm.GetUtilsAsync(ctx);

            // Each session gets its own definition: the ARM StructDef holds the form's values.
            ArmStructDef arm = await LoadArmStructDefAsync(utils, transId);

            var parser = new AxParser(utils, arm);
            try
            {
                await utils.RestoreSessionGlobalsToParser(parser);
            }
            catch (Exception ex)
            {
                // The global types come from Redis; without them every global is a character variable.
                Log.Warning(ex, "Global variable types are unavailable; registering globals as character variables.");
                foreach (KeyValuePair<string, string> global in utils._globalVars)
                {
                    parser.RegisterVar(global.Key, "c", global.Value ?? string.Empty);
                }
            }

            arm.AxParser = parser;

            var validate = new Validate(utils, _arm.Trace)
            {
                _sdef = arm,
                _common = utils,
                _parser = parser,
            };
            validate.PrepareExps();
            if (!await validate.InitValidateAsync(transId))
            {
                throw new InvalidOperationException($"The validation of form '{transId}' could not be initialised.");
            }

            StructDef storeDef = ArmStructDefMapper.ToStoreStructDef(arm, transId);
            IFormDataStoreMDMap? mdMap = arm.MdMaps is { Count: > 0 } ? new ArmFormDataStoreMDMap(arm, utils._dbHelper) : null;
            var store = new FormDataStore(_db, _runtime, storeDef, transId, mdMap: mdMap)
            {
                UserName = ArmAxpertRuntime.FormUser(ctx),
                SDEvaluateExpr = expression =>
                {
                    parser.Evaluate(expression);
                    return parser.Value;
                },
            };
            await store.SetPrimaryTableNameAsync(ArmStructDefMapper.ToStructInfo(arm, transId).PrimaryTable);

            var session = new ArmFormSession(transId, arm, parser, validate, store, _db,
                target => CreateArmSessionAsync(ctx, target));

            // ParserObject: what SaveAmend stores of the form's parser.
            store.ParserGetVarValue = parser.GetVarValue;
            store.ParserVarList = session.ParserVariables;
            return session;
        }

        /// <summary>
        /// ASBDataObj.CheckForAccess is in uASBDataObj, which is not in the sources, and ARM's
        /// permission model (roles and dimensions of an ARM session) is not the Axpert one. The
        /// access is reported as unchecked (''), which the callers treat as full access, as the
        /// Pascal did when no check ran. Open item: port CheckForAccess when uASBDataObj is supplied.
        /// </summary>
        public Task<string> CheckForAccessAsync(PegActionsContext ctx, string transId)
        {
            Log.Warning("CheckForAccess({TransId}) is not migrated (uASBDataObj); access is reported as unchecked.", transId);
            return Task.FromResult(string.Empty);
        }

        private async Task<ArmStructDef> LoadArmStructDefAsync(Utils utils, string transId)
        {
            ArmStructDef arm = await ArmStructDef.CreateAsync(transId, utils, _arm.Trace);
            if (arm.Flds == null || arm.Flds.Count == 0 || arm.Frames == null || arm.Frames.Count == 0)
            {
                arm.Dispose();
                throw new InvalidOperationException($"The form definition of '{transId}' was not found.");
            }

            return arm;
        }
    }
}
