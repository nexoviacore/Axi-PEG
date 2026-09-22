using System.Collections.Generic;
using System.Threading.Tasks;
using AxPeg.Dtos;

namespace AxPeg.Services.Interfaces
{
    public interface IFormPersistenceService
    {
        Task<FormPersistenceResult> StoreTransAsync(string appName, string primaryTableName, IReadOnlyCollection<FieldRecord> fields);
    }
}
