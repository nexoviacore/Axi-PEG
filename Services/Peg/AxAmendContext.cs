using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxPeg.Services.Storage;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// Request-local state of one TAxAmend object (ADR 0004): the objects its host assigned
    /// (storedata, Parser, DBCall, delrowsnode, CallValidateAndSave) and its private lists
    /// (slFieldList, slParserList, slRecordIdList).
    /// </summary>
    public sealed class AxAmendContext
    {
        /// <summary>FormDataStore (TStoreData(StoreDataObject) or the dbCall's store data). Null means not assigned.</summary>
        public FormDataStore? FormDataStore { get; set; }

        /// <summary>DBCall: the form session of AcceptAmend; null in SaveAmend.</summary>
        public IAxAmendFormSession? DBCall { get; set; }

        /// <summary>Parser.Varlist with VarTypeStr. Null means the parser (or its Varlist) is not assigned.</summary>
        public Func<IReadOnlyList<KeyValuePair<string, string>>>? ParserVarList { get; set; }

        /// <summary>Parser.GetVarValue(name).</summary>
        public Func<string, string>? ParserGetVarValue { get; set; }

        /// <summary>Parser.RegisterVar(name, type, value).</summary>
        public Action<string, char, string>? ParserRegisterVar { get; set; }

        /// <summary>delRowsNode: the client's &lt;delrows&gt; node of the save.</summary>
        public XElement? DelRowsNode { get; set; }

        /// <summary>CallValidateAndSave: the host's validate-and-save callback (AcceptAmend).</summary>
        public Func<Task<string>>? CallValidateAndSave { get; set; }

        /// <summary>gf.UserName. LoadDataFromAxAmend replaces it with the amendment's AmendedBy.</summary>
        public string UserName { get; set; } = string.Empty;

        /// <summary>gf.sessionid.</summary>
        public string SessionId { get; set; } = string.Empty;

        // ---- TAxAmend private lists ----

        public List<string> FieldList { get; } = new();
        public List<string> ParserList { get; } = new();
        public List<string> RecordIdList { get; } = new();
    }
}
