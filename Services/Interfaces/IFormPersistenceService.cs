using System.Collections.Generic;
using System.Threading.Tasks;
using AxPeg.Dtos;

namespace AxPeg.Services.Interfaces
{
    public interface IFormPersistenceService
    {
        Task<FormPersistenceResult> StoreTransAsync(string appName, string primaryTableName, IReadOnlyCollection<FieldRecord> fields);
        Task CancelTransAsync(string appName, string primaryTableName, double recordId, string userName, string remarks);
        IReadOnlyList<FieldRecord> EndSave(IReadOnlyCollection<FieldRecord> fields, FormPersistenceResult persistenceResult);
        Task<IReadOnlyList<FieldRecord>> LoadTransAsync(string appName, string primaryTableName, double recordId, int frameNo = 0, int rowNo = 1);
    }
}
