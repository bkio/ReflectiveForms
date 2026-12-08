using System.Collections.Concurrent;
using System.Reflection;
using CrossCloudKit.Database.Basic;
using CrossCloudKit.Interfaces;
using CrossCloudKit.Interfaces.Classes;
using CrossCloudKit.Interfaces.Enums;
using CrossCloudKit.Interfaces.Records;
using CrossCloudKit.Memory.Basic;
using CrossCloudKit.Utilities.Common;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ReflectiveForms.Core.Attributes.Fields;
using ReflectiveForms.Core.Models;
using ReflectiveForms.Core.Models.ReservedEntityTypes;
using ReflectiveForms.Core.Repositories;
using Xunit;

namespace ReflectiveForms.Core.Tests;

// Other rows copy an entity's rendered title (a child's parent name, a tag or author name), and finding those rows
// scans a whole peek-overview table. An update fixes them up only when the title changed.
public class TitleRenderedChangedTests
{
    private static JObject WithTitle(string? rendered) =>
        rendered == null ? new JObject() : new JObject { ["title"] = new JObject { ["rendered"] = rendered } };

    [Fact]
    public void UnchangedTitle_IsNotAChange()
    {
        var newBody = WithTitle("Fix the door");
        newBody["status"] = "Done";

        EntityRepositoryService.TitleRenderedChanged(WithTitle("Fix the door"), newBody).Should().BeFalse();
    }

    [Theory]
    [InlineData("Fix the door", "Fix the window")]
    [InlineData("Fix the door", "fix the door")]
    [InlineData(null, "Fix the door")]
    [InlineData("Fix the door", null)]
    public void ChangedAddedOrRemovedTitle_IsAChange(string? oldTitle, string? newTitle)
    {
        EntityRepositoryService.TitleRenderedChanged(WithTitle(oldTitle), WithTitle(newTitle)).Should().BeTrue();
    }

    [Fact]
    public void NoTitleOnEitherSide_IsNotAChange()
    {
        EntityRepositoryService.TitleRenderedChanged(WithTitle(null), new JObject { ["title"] = new JObject() })
            .Should().BeFalse();
    }
}

/// <summary>Forwards every call to a real database service and records which tables were scanned with a filter.</summary>
public class FilteredScanSpy : DispatchProxy
{
    private IDatabaseService _target = null!;
    public ConcurrentQueue<string> ScannedTables { get; } = new();

    public static IDatabaseService Wrap(IDatabaseService target)
    {
        var proxy = Create<IDatabaseService, FilteredScanSpy>();
        ((FilteredScanSpy)(object)proxy)._target = target;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name.StartsWith("ScanTableWithFilter", StringComparison.Ordinal))
            ScannedTables.Enqueue((string)args![0]!);
        return targetMethod.Invoke(_target, args);
    }
}

public sealed class WorkItemFields : EntityFieldsModel
{
    [JsonProperty("status"), Text(label: "Status", instructions: "", mandatory: false, placeholderText: "")]
    public string Status { get; set; } = "";
}

// Shares the "AI" collection because RfConfiguration is process-global and those tests replace it.
[Collection("AI")]
public sealed class UpdateOneFixUpBehaviourTests : IDisposable
{
    private const string WorkItem = "work-item";

    private readonly string _storagePath = Directory.CreateTempSubdirectory("rf-title-fixup-").FullName;
    private readonly MemoryServiceBasic _memory;
    private readonly DatabaseServiceBasic _database;
    private readonly FilteredScanSpy _spy;
    private readonly EntityRepositoryService _repository;
    private readonly CancellationToken _token = new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token;

    public UpdateOneFixUpBehaviourTests()
    {
        Environment.SetEnvironmentVariable("CROSSCLOUDKIT_DEBUG_PANEL_DISABLED", "true");

        _memory = new MemoryServiceBasic(basePath: _storagePath);
        _database = new DatabaseServiceBasic("rf", _memory, _storagePath);
        // The repository sets these itself, but cannot see through the spy.
        _database.SetOptions(new DbOptions
        {
            AutoSortArrays = DbAutoSortArrays.No,
            AutoConvertRoundableFloatToInt = DbAutoConvertRoundableFloatToInt.Yes
        });
        var spiedDatabase = FilteredScanSpy.Wrap(_database);
        _spy = (FilteredScanSpy)(object)spiedDatabase;

        var pubSub = new Mock<IPubSubService>();
        pubSub.Setup(p => p.IsInitialized).Returns(true);
        var files = new Mock<IFileService>();
        files.Setup(f => f.IsInitialized).Returns(true);

        var builder = new RfConfigurationBuilder
        {
            RepositoryServiceConfiguration = new EntityRepositoryServiceConfiguration(
                spiedDatabase, _memory, pubSub.Object, new FileServiceConfiguration(files.Object, "test-bucket")),
            RootUserCredentials = new RootUserCredentials("root@test.com", "password"),
            Logger = new Mock<ILogger>().Object,
            EndpointConfiguration = new Endpoints.EndpointConfiguration
            {
                RootPath = "/rf",
                PublicUrlRootForApi = "http://localhost/rf/api/",
                PublicFrontendBaseUrl = "http://localhost:3000",
                JwtSecret = "test-secret-key-12345678901234567890"
            },
            EntityTypes = new List<EntityConfigurationBuilderBase>
            {
                new EntityConfigurationBuilder<WorkItemFields>
                {
                    EntityName = WorkItem,
                    EntityReadableNameSingular = "Work Item",
                    EntityReadableNamePlural = "Work Items",
                    SupportsFrontendEdit = true,
                    HasParentChildRelationship = true,
                    HasAuthor = true,
                    HasTags = true,
                    HasCategories = true,
                    RequireGlobalTitleUniqueness = false,
                    OptionalTitleSanityCheck = null
                }
            }
        };
        _repository = builder.RepositoryService;

        SetRfConfiguration(builder);
    }

    public void Dispose()
    {
        SetRfConfiguration(null);
        _database.Dispose();
        Directory.Delete(_storagePath, recursive: true);
    }

    private static void SetRfConfiguration(RfConfigurationBuilder? builder)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        typeof(RfConfiguration).GetField("_configuration", flags).NotNull().SetValue(null, builder);
        typeof(RfConfiguration).GetField("_initialized", flags).NotNull().SetValue(null, builder != null);
    }

    [Fact]
    public async Task UpdateThatKeepsTheTitle_ScansNoTable()
    {
        var parent = await CreateWorkItemAsync("Building A");
        var child = await CreateWorkItemAsync("Fix the door", parent);
        _spy.ScannedTables.Clear();

        var statusOnly = await UpdateWorkItemAsync(parent, new JObject { ["fields"] = new JObject { ["status"] = "Done" } });
        var sameTitleResent = await UpdateWorkItemAsync(parent, TitleBody("Building A"));

        statusOnly["fields"]!["status"]!.Value<string>().Should().Be("Done");
        sameTitleResent["title"]!["rendered"]!.Value<string>().Should().Be("Building A");
        _spy.ScannedTables.Should().BeEmpty();
        (await PeekAsync(WorkItem, child))["parent"]!.Value<string>().Should().Be("Building A");
    }

    [Fact]
    public async Task UpdateThatChangesTheTitle_RenamesTheParentOnChildRows()
    {
        var parent = await CreateWorkItemAsync("Building A");
        var child = await CreateWorkItemAsync("Fix the door", parent);
        _spy.ScannedTables.Clear();

        await UpdateWorkItemAsync(parent, TitleBody("Building B"));

        _spy.ScannedTables.Should().Equal($"{WorkItem}-peek-overview");
        var childRow = await PeekAsync(WorkItem, child);
        childRow["parent"]!.Value<string>().Should().Be("Building B");
        childRow.Properties().Select(p => p.Name).Should().NotContain("Parent");
    }

    [Fact]
    public async Task TagUpdate_FixesRowsShowingItOnlyOnRename()
    {
        var tag = await CreateAsync<TaxonomyEntityFieldsModel>(RfReservedEntities.TagsEntityName, TitleBody("Urgent"));
        var item = await CreateWorkItemAsync("Fix the door", tags: tag);
        _spy.ScannedTables.Clear();

        await UpdateAsync<TaxonomyEntityFieldsModel>(RfReservedEntities.TagsEntityName, tag, TitleBody("Urgent"));
        _spy.ScannedTables.Should().NotContain(table => table.EndsWith("-peek-overview"));

        await UpdateAsync<TaxonomyEntityFieldsModel>(RfReservedEntities.TagsEntityName, tag, TitleBody("Later"));
        (await PeekAsync(WorkItem, item))["tags"]!.Values<string>().Should().Equal("Later");
    }

    [Fact]
    public async Task UserUpdate_FixesAuthoredRowsOnlyOnRename()
    {
        var roleBody = TitleBody("Editor");
        roleBody["fields"] = new JObject
        {
            ["capabilities"] = new JArray(new JObject { ["entity_type"] = WorkItem, ["allow_read"] = true })
        };
        var role = await CreateAsync<IamRoleEntityFieldsModel>(RfReservedEntities.IamRoleEntityName, roleBody);
        var userBody = TitleBody("Alex");
        userBody["fields"] = new JObject
        {
            ["email_address"] = "alex@test.com",
            ["generate_password"] = true,
            ["roles"] = new JArray(new JObject { ["role"] = role })
        };
        var user = await CreateAsync<UserEntityFieldsModel>(RfReservedEntities.UsersEntityName, userBody);
        var item = await CreateWorkItemAsync("Fix the door", author: user);
        _spy.ScannedTables.Clear();

        await UpdateAsync<UserEntityFieldsModel>(RfReservedEntities.UsersEntityName, user, TitleBody("Alex"));
        _spy.ScannedTables.Should().NotContain(table => table.EndsWith("-peek-overview"));

        await UpdateAsync<UserEntityFieldsModel>(RfReservedEntities.UsersEntityName, user, TitleBody("Sam"));
        (await PeekAsync(WorkItem, item))["author"]!.Value<string>().Should().Be("Sam");
    }

    private static JObject TitleBody(string title) => new() { ["title"] = new JObject { ["rendered"] = title } };

    private Task<int> CreateWorkItemAsync(string title, int parent = -1, int author = -1, int? tags = null)
    {
        var body = TitleBody(title);
        body["parent"] = parent;
        body["author"] = author;
        body["tags"] = tags == null ? new JArray() : new JArray(tags.Value);
        body["categories"] = new JArray();
        return CreateAsync<WorkItemFields>(WorkItem, body);
    }

    private async Task<int> CreateAsync<T>(string entityName, JObject body) where T : EntityFieldsModel, new()
    {
        var result = await _repository.PutOneAsync<T>(entityName, body, _token);
        result.IsSuccessful.Should().BeTrue(result.IsSuccessful ? "" : result.ErrorMessage);
        return result.Data["id"]!.Value<int>();
    }

    private Task<JObject> UpdateWorkItemAsync(int id, JObject body) => UpdateAsync<WorkItemFields>(WorkItem, id, body);

    private async Task<JObject> UpdateAsync<T>(string entityName, int id, JObject body) where T : EntityFieldsModel, new()
    {
        var result = await _repository.UpdateOneAsync<T>(
            entityName, id, body, EntityUpdaterIdentity.NormalUpdate(999, "editor@test.com"), _token);
        result.IsSuccessful.Should().BeTrue(result.IsSuccessful ? "" : result.ErrorMessage);
        return result.Data;
    }

    private async Task<JObject> PeekAsync(string entityName, int id)
    {
        var result = await _database.GetItemAsync($"{entityName}-peek-overview", new DbKey("id", id), null, _token);
        result.IsSuccessful.Should().BeTrue(result.IsSuccessful ? "" : result.ErrorMessage);
        return result.Data.NotNull();
    }
}
