using System.Data;
using System.Text.Json;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services;
using AxPeg.Services.Interfaces;
using Moq;
using Xunit;

namespace AxPeg.Tests;

public class AxPegActionsServiceTests
{
    [Fact]
    public async Task ApproveTaskAsync_commits_status_and_history_before_publishing_notification()
    {
        var repository = new Mock<IStoreDataRepository>();
        var publisher = new Mock<IRabbitMQPublisher>();
        var email = new Mock<IEmailService>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(CreateTaskDetails());
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
        publisher.Setup(x => x.PushToQueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        var service = new AxPegActionsService(repository.Object, publisher.Object, email.Object);

        bool result = await service.ApproveTaskAsync("app", "task-1", "O'Connor", "Looks good: 'approved'.");

        Assert.True(result);
        repository.Verify(x => x.BeginTransactionAsync(), Times.Once);
        repository.Verify(x => x.CommitTransactionAsync(), Times.Once);
        repository.Verify(x => x.RollbackTransactionAsync(), Times.Never);
        repository.Verify(x => x.ExecuteNonQueryAsync(It.Is<string>(sql =>
            sql.Contains("approvedby = 'O''Connor'", StringComparison.Ordinal) &&
            sql.Contains("comments = 'Looks good: ''approved''.'", StringComparison.Ordinal))), Times.Once);
        repository.Verify(x => x.ExecuteNonQueryAsync(It.Is<string>(sql =>
            sql.Contains("INSERT INTO axactivetaskstatus", StringComparison.Ordinal))), Times.Once);
        publisher.Verify(x => x.PushToQueueAsync("app", "peg_notifications", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ApproveTaskAsync_rolls_back_without_notification_when_task_is_not_active()
    {
        var repository = new Mock<IStoreDataRepository>();
        var publisher = new Mock<IRabbitMQPublisher>();
        var email = new Mock<IEmailService>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(CreateTaskDetails());
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(0);
        var service = new AxPegActionsService(repository.Object, publisher.Object, email.Object);

        bool result = await service.ApproveTaskAsync("app", "task-1", "user", "comment");

        Assert.False(result);
        repository.Verify(x => x.BeginTransactionAsync(), Times.Once);
        repository.Verify(x => x.CommitTransactionAsync(), Times.Never);
        repository.Verify(x => x.RollbackTransactionAsync(), Times.Once);
        publisher.Verify(x => x.PushToQueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ApproveTaskAsync_returns_success_when_notification_fails_after_commit()
    {
        var repository = new Mock<IStoreDataRepository>();
        var publisher = new Mock<IRabbitMQPublisher>();
        var email = new Mock<IEmailService>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(CreateTaskDetails());
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
        publisher.Setup(x => x.PushToQueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("RabbitMQ unavailable"));
        var service = new AxPegActionsService(repository.Object, publisher.Object, email.Object);

        bool result = await service.ApproveTaskAsync("app", "task-1", "user", "comment");

        Assert.True(result);
        repository.Verify(x => x.CommitTransactionAsync(), Times.Once);
        repository.Verify(x => x.RollbackTransactionAsync(), Times.Never);
    }

    [Fact]
    public async Task GetSaveFormPayLoadAsync_replaces_legacy_transid_and_recdata_before_wrapping()
    {
        var service = new AxPegActionsService(
            new Mock<IStoreDataRepository>().Object,
            new Mock<IRabbitMQPublisher>().Object,
            new Mock<IEmailService>().Object);

        string payload = await service.GetSaveFormPayLoadAsync(
            "app",
            "{\"username\":\"admin\",\"transid\":\"old\",\"recdata\":{\"old\":true}}",
            "sales",
            "[{\"dc1\":[]}]"
        );

        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement saveData = document.RootElement.GetProperty("savedata");
        Assert.Equal("admin", saveData.GetProperty("username").GetString());
        Assert.Equal("sales", saveData.GetProperty("transid").GetString());
        Assert.Equal("dc1", saveData.GetProperty("recdata")[0].EnumerateObject().Single().Name);
        Assert.False(saveData.TryGetProperty("input", out _));
    }

    [Fact]
    public async Task GetUserMailIdAsync_reads_and_trims_the_axusers_email()
    {
        var users = new DataTable();
        users.Columns.Add("Email");
        users.Rows.Add("  reviewer@example.test  ");
        var repository = new Mock<IStoreDataRepository>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(users);
        var service = new AxPegActionsService(repository.Object, new Mock<IRabbitMQPublisher>().Object, new Mock<IEmailService>().Object);

        string email = await service.GetUserMailIdAsync("app", "reviewer");

        Assert.Equal("reviewer@example.test", email);
        repository.Verify(x => x.ExecuteQueryAsync("SELECT Email FROM Axusers WHERE username = 'reviewer'"), Times.Once);
    }

    [Fact]
    public async Task SaveFormAsync_persists_legacy_field_records()
    {
        var persistence = new Mock<IFormPersistenceService>();
        persistence.Setup(x => x.StoreTransAsync("app", "orders", It.IsAny<IReadOnlyCollection<AxPeg.Dtos.FieldRecord>>()))
            .ReturnsAsync(new AxPeg.Dtos.FormPersistenceResult
            {
                RecordIds = new Dictionary<string, double> { ["orders:1"] = 42 }
            });
        var service = new AxPegActionsService(
            new Mock<IStoreDataRepository>().Object,
            new Mock<IRabbitMQPublisher>().Object,
            new Mock<IEmailService>().Object,
            persistence.Object);

        string result = await service.SaveFormAsync("app", """
            {"savedata":{"primarytable":"orders","fieldrecords":[{"tableName":"orders","fieldName":"status","value":"new","rowNo":1}]}}
            """, "sales", "approve");

        using JsonDocument response = JsonDocument.Parse(result);
        Assert.Equal("success", response.RootElement.GetProperty("status").GetString());
        Assert.Equal(42, response.RootElement.GetProperty("recordids").GetProperty("orders:1").GetDouble());
        persistence.Verify(x => x.StoreTransAsync("app", "orders", It.Is<IReadOnlyCollection<AxPeg.Dtos.FieldRecord>>(fields => fields.Count == 1)), Times.Once);
    }

    [Fact]
    public async Task CheckTaskAsync_persists_status_history_and_user_data_together()
    {
        var repository = new Mock<IStoreDataRepository>();
        var publisher = new Mock<IRabbitMQPublisher>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(CreateTaskDetails());
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
        publisher.Setup(x => x.PushToQueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        var service = new AxPegActionsService(repository.Object, publisher.Object, new Mock<IEmailService>().Object);

        bool result = await service.CheckTaskAsync("app", "task-1", "reviewer", "checked", "{\"answer\":true}");

        Assert.True(result);
        repository.Verify(x => x.BeginTransactionAsync(), Times.Once);
        repository.Verify(x => x.CommitTransactionAsync(), Times.Once);
        repository.Verify(x => x.ExecuteNonQueryAsync(It.Is<string>(sql => sql.Contains("status = 'Checked'", StringComparison.Ordinal))), Times.Once);
        repository.Verify(x => x.ExecuteNonQueryAsync(It.Is<string>(sql => sql.Contains("INSERT INTO AxActiveTaskData", StringComparison.Ordinal))), Times.Once);
    }

    private static DataTable CreateTaskDetails()
    {
        var table = new DataTable();
        table.Columns.Add("processname");
        table.Columns.Add("taskname");
        table.Columns.Add("tasktype");
        table.Columns.Add("indexno");
        table.Columns.Add("subindexno");
        table.Columns.Add("priorindex");
        table.Columns.Add("keyfield");
        table.Columns.Add("keyvalue");
        table.Columns.Add("transid");
        table.Rows.Add("Proc", "Review", "Approval", "1", "1", "0", "recordid", "42", "trn");
        return table;
    }
}
