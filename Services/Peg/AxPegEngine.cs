using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Interfaces;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// Behavioral-parity port of TAxPEG (PegModulesPascal/uAxPEG 1.pas).
    /// Method names follow the Pascal routines so each can be compared with its source.
    /// The engine never opens, commits or closes the connection: the caller owns the
    /// transaction, as TStoreData owned it for TAxPEG.
    /// </summary>
    public sealed partial class AxPegEngine : PegSqlBase, IAxPegEngine
    {
        private readonly IPegTaskActions _actions;
        private readonly IPegNotificationPublisher _publisher;
        private readonly IPegAmendmentStore _amendments;

        public AxPegEngine(IStoreDataRepository db, IAxRuntime runtime, IPegTaskActions actions, IPegNotificationPublisher publisher, IPegAmendmentStore amendments)
            : base(db, runtime)
        {
            _amendments = amendments;
            _actions = actions;
            _publisher = publisher;
        }

        // ---- Host callbacks -------------------------------------------------------

        private static string FieldValue(PegContext ctx, string fieldName) =>
            ctx.GetFieldValue?.Invoke(fieldName, 1) ?? string.Empty;

        /// <summary>EvalExpr: '' when no evaluator is assigned, as in the Pascal.</summary>
        public string EvalExpr(PegContext ctx, string expression)
        {
            if (ctx.EvaluateExpression != null)
            {
                return ctx.EvaluateExpression(expression) ?? string.Empty;
            }

            Log.Debug("EvalExpr/unable evaluate Expr {Expression}", expression);
            return string.Empty;
        }

        /// <summary>RegisterToParser.</summary>
        public void RegisterToParser(PegContext ctx, string varName, string varType, string varValue)
        {
            if (ctx.RegisterVariable != null)
            {
                ctx.RegisterVariable(varName, varType, varValue);
            }
            else
            {
                Log.Debug("RegisterToParser/unable register variable {VarName}", varName);
            }
        }

        /// <summary>GetPEGTaskEventDateTime: one timestamp shared by every row written for a task.</summary>
        public string GetPEGTaskEventDateTime(PegContext ctx)
        {
            if (ctx.PEGTaskEventDateTime == string.Empty)
            {
                ctx.PEGTaskEventDateTime = _runtime.GetDateTimeStampString();
            }

            return ctx.PEGTaskEventDateTime;
        }

        // ---- Data access (per-context database type) -------------------------------

        private async Task<string> DbTypeAsync(PegContext ctx)
        {
            if (ctx.DbType == string.Empty)
            {
                ctx.DbType = await DbTypeAsync();
            }

            return ctx.DbType;
        }

        private async Task<bool> IsOracleAsync(PegContext ctx) => await DbTypeAsync(ctx) == "oracle";

        private Task<bool> TableFoundAsync(PegContext ctx, string tableName) => TableFoundAsync(tableName);
    }
}
