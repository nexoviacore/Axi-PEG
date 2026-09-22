using System.Collections.Generic;

namespace AxPeg.Dtos
{
    public class FormPersistenceResult
    {
        public IReadOnlyDictionary<string, double> RecordIds { get; init; } = new Dictionary<string, double>();
    }
}
