using System.Threading.Tasks;

namespace AxPeg.Lib.Interfaces
{
    /// <summary>
    /// Axpert runtime helpers that the Pascal used but whose source is not in the
    /// provided legacy modules (TDbManager.Gen_id and gf.GetDateTimeStampString).
    /// </summary>
    public interface IAxRuntime
    {
        /// <summary>dbm.Gen_id(connection): a new numeric id, returned as FloatToStr would format it.</summary>
        Task<string> GenerateIdAsync();

        /// <summary>gf.GetDateTimeStampString: 'yyyyMMddHHmmssfff' (the format ConvertTimestampToDateTime parses).</summary>
        string GetDateTimeStampString();
    }
}
