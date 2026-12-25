using System.Collections.Generic;
using System.Threading.Tasks;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.Storage;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// What TAxAmend.AcceptAmend used of the TDbCall it was given (AxAmend.DBCall,
    /// AxAmend.storedata, AxAmend.Parser). A form session that cannot offer these cannot
    /// apply an amendment.
    /// </summary>
    /// <remarks>
    /// The form runtime keeps the values twice (the ported store data and the ARM form
    /// definition that validates them), so the row deletes and values AcceptAmend restores go
    /// through <see cref="DeleteRowAsync"/> and <see cref="SubmitValue"/>, which change both.
    /// </remarks>
    public interface IAxAmendFormSession : IPegFormSession
    {
        /// <summary>dbCall.storedata.</summary>
        FormDataStore Store { get; }

        /// <summary>dbCall.NewMaxRows: the row count of each frame, rebuilt after the amendment is restored.</summary>
        List<string> NewMaxRows { get; }

        /// <summary>dbCall.Parser.Varlist with VarTypeStr: each parser variable and its type character.</summary>
        IReadOnlyList<KeyValuePair<string, string>> ParserVariables();

        /// <summary>dbCall.storedata.DeleteRow(frameNo, rowNo).</summary>
        Task DeleteRowAsync(int frameNo, int rowNo);

        /// <summary>FormDataStore.SubmitValue(fieldName, rowNo, value, oldValue, idValue, oldIdValue, recordId).</summary>
        void SubmitValue(string fieldName, int rowNo, string value, string oldValue, double idValue, double oldIdValue, double recordId);
    }
}
