using VideoSorter.Core.Models;

namespace VideoSorter.Core.Repositories;

// Implements spec §3: Data Model - Operation Log Repository Interface
public interface IOperationLogRepository
{
    long CreateLog(OperationLogRecord record);
    OperationLogHeader? GetHeaderById(long id);
    OperationLogRecord? GetRecordById(long id);
    IEnumerable<OperationLogHeader> GetAllHeaders();
    bool UpdateStatus(long id, string status);
}
