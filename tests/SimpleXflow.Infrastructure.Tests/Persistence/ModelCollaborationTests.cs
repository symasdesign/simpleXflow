using Microsoft.EntityFrameworkCore;
using SimpleXflow.Application.Projects;
using SimpleXflow.Domain.Workspaces;
using SimpleXflow.Infrastructure.Identity;
using SimpleXflow.Infrastructure.Persistence;
using SimpleXflow.Infrastructure.Projects;
using SimpleXflow.Infrastructure.Tests.Fakes;
using SimpleXflow.Infrastructure.Tests.Fixtures;
using SimpleXflow.Infrastructure.Workspaces;

namespace SimpleXflow.Infrastructure.Tests.Persistence;

public sealed class ModelCollaborationTests : IDisposable
{
    private readonly SqliteDatabase database = new();
    private readonly string owner = "owner";
    private readonly string guest = "guest";

    [Theory]
    [InlineData("Editor", true)]
    [InlineData("Viewer", false)]
    public async Task SharedMembers_ReadModelButOnlyEditorsCanSave(string role, bool canEdit)
    {
        var (workspace, project, model) = await ArrangeAsync(role);
        await using var context = database.CreateContext(database.TenantB, guest);
        var service = Service(context, database.TenantB, guest);
        var detail = await service.GetProjectAsync(model);
        Assert.NotNull(detail);
        Assert.Equal(workspace, detail.WorkspaceId);
        Assert.Equal(canEdit, detail.CanEdit);
        Assert.False(detail.CanManage);
        Assert.Single(await service.GetProjectsAsync());
        if (canEdit)
        {
            Assert.Equal(1, await service.UpdateProjectAsync(model, new("Shared", "<changed />", "<logic />", detail.Revision)));
            Assert.Equal("guest@example.test", (await service.GetProjectAsync(model))!.LastEditedBy);
            Assert.Equal(2, (await service.GetVersionsAsync(model)).Count);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProjectAsync(model, new("Shared", "<changed />", null, detail.Revision)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RenameProjectAsync(model, "Renamed", detail.Revision));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateProjectAsync(new("Illegal", "<model />", WorkspaceProjectId: project)));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteProjectAsync(model, 0));
    }

    [Fact]
    public async Task SameOrganizationWithoutMembership_CannotReadOrModifyWorkspaceModel()
    {
        var (_, _, model) = await ArrangeAsync();
        await using (var setup = database.CreateContext())
        {
            setup.Users.Add(User("colleague", database.TenantA));
            await setup.SaveChangesAsync();
        }
        await using var context = database.CreateContext(database.TenantA, "colleague");
        var service = Service(context, database.TenantA, "colleague");
        Assert.Empty(await service.GetProjectsAsync());
        Assert.Null(await service.GetProjectAsync(model));
        Assert.Empty(await context.ProjectVersions.ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProjectAsync(model, new("Illegal", "<xml />", null, 0)));
    }

    [Fact]
    public async Task StaleSave_IsRejectedAndDoesNotOverwriteModelOrAddHistory()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var first = database.CreateContext(database.TenantA, owner);
        await using var second = database.CreateContext(database.TenantB, guest);
        var firstService = Service(first, database.TenantA, owner);
        var secondService = Service(second, database.TenantB, guest);
        var stale = await secondService.GetProjectAsync(model);
        Assert.Equal(1, await firstService.UpdateProjectAsync(model, new("Shared", "<first />", null, 0)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => secondService.UpdateProjectAsync(model, new("Shared", "<stale />", null, stale!.Revision)));
        Assert.Equal("<first />", (await secondService.GetProjectAsync(model))!.BpmnXml);
        Assert.Equal(2, (await secondService.GetVersionsAsync(model)).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => secondService.UpdateProjectAsync(model, new("Shared", "<no-revision />", null)));
    }

    [Fact]
    public async Task RevokingMember_RemovesAccessInAlreadyOpenCircuit()
    {
        var (workspace, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantB, guest);
        var service = Service(context, database.TenantB, guest);
        Assert.NotNull(await service.GetProjectAsync(model));
        await using (var admin = database.CreateContext(database.TenantA, owner))
        {
            await new WorkspaceService(admin, new TestTenantContext(database.TenantA, owner)).RemoveMemberAsync(workspace, guest);
        }
        Assert.Null(await service.GetProjectAsync(model));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProjectAsync(model, new("Shared", "<revoked />", null, 0)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.HeartbeatAsync(model));
    }

    [Fact]
    public async Task RestoreAndRelease_RequireAdminAndPreserveCompleteHistory()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var original = Assert.Single(await service.GetVersionsAsync(model));
        await service.UpdateProjectAsync(model, new("Shared", "<changed />", null, 0));
        Assert.Equal(2, await service.RestoreVersionAsync(model, original.Id, 1));
        Assert.Equal("<original />", (await service.GetProjectAsync(model))!.BpmnXml);
        Assert.Equal(3, (await service.GetVersionsAsync(model)).Count);
        await service.ReleaseVersionAsync(model, original.Id);
        Assert.NotNull((await service.GetVersionsAsync(model)).Single(item => item.Id == original.Id).ReleasedUtc);
        await using var guestContext = database.CreateContext(database.TenantB, guest);
        var guestService = Service(guestContext, database.TenantB, guest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestService.RestoreVersionAsync(model, original.Id, 2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestService.ReleaseVersionAsync(model, original.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestService.CreateVersionAsync(model, "Release", DateTimeOffset.UtcNow.AddDays(1)));
    }

    [Fact]
    public async Task DeleteChecksRevision_AndCascadesVersionsAndPresence()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        await service.HeartbeatAsync(model);
        await service.UpdateProjectAsync(model, new("Shared", "<changed />", null, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteProjectAsync(model, 0));
        await service.DeleteProjectAsync(model, 1);
        await using var verification = database.CreateContext();
        Assert.Empty(await verification.Projects.ToListAsync());
        Assert.Empty(await verification.ProjectVersions.ToListAsync());
        Assert.Empty(await verification.ModelEditingPresences.ToListAsync());
    }

    [Fact]
    public async Task PresenceShowsActiveOtherEditorsAndExpires()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var ownerContext = database.CreateContext(database.TenantA, owner);
        await using var guestContext = database.CreateContext(database.TenantB, guest);
        var ownerService = Service(ownerContext, database.TenantA, owner);
        var guestService = Service(guestContext, database.TenantB, guest);
        Assert.Empty(await ownerService.HeartbeatAsync(model));
        Assert.Equal(owner, Assert.Single(await guestService.HeartbeatAsync(model)).UserId);
        Assert.Equal(guest, Assert.Single(await ownerService.HeartbeatAsync(model)).UserId);
        await using (var setup = database.CreateContext())
        {
            (await setup.ModelEditingPresences.SingleAsync(item => item.UserId == guest)).LastSeenUtc = DateTimeOffset.UtcNow.AddMinutes(-2);
            await setup.SaveChangesAsync();
        }
        Assert.Empty(await ownerService.HeartbeatAsync(model));
        await ownerService.LeaveModelAsync(model);
        Assert.Empty(await guestService.HeartbeatAsync(model));
    }

    [Fact]
    public async Task DefaultCreateForAuthenticatedUser_AlwaysCreatesContainedModel()
    {
        await SeedUsersAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var model = await service.CreateProjectAsync(new("Demo", "<demo />"));
        var detail = await service.GetProjectAsync(model);
        Assert.NotNull(detail!.WorkspaceId);
        Assert.NotNull(detail.WorkspaceProjectId);
        Assert.Single(await context.Workspaces.ToListAsync());
        Assert.Single(await context.WorkspaceMembers.ToListAsync());
        await service.CreateProjectAsync(new("Second", "<second />"));
        Assert.Single(await context.Workspaces.ToListAsync());
        Assert.Single(await context.WorkspaceProjects.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentOperationsOnSameCircuit_AreSerialized()
    {
        var (workspace, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var workspaces = new WorkspaceService(context, new TestTenantContext(database.TenantA, owner));
        await Task.WhenAll(service.HeartbeatAsync(model), service.GetVersionsAsync(model), workspaces.GetWorkspaceAsync(workspace), service.GetProjectsAsync());
    }

    [Fact]
    public async Task ModelNames_AreUniqueOnlyWithinProjectAndFolder()
    {
        var (workspace, project, _) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var workspaces = new WorkspaceService(context, new TestTenantContext(database.TenantA, owner));
        var otherProject = await workspaces.CreateProjectAsync(workspace, "Other project");
        var inFolder = await service.CreateProjectAsync(new("Shared", "<folder />", WorkspaceProjectId: project, FolderPath: "Design"));
        var inProject = await service.CreateProjectAsync(new("Shared", "<project />", WorkspaceProjectId: otherProject));
        var sameLocation = await service.CreateProjectAsync(new("Shared", "<duplicate />", WorkspaceProjectId: project));
        Assert.Equal("Shared", (await service.GetProjectAsync(inFolder))!.Name);
        Assert.Equal("Shared", (await service.GetProjectAsync(inProject))!.Name);
        Assert.Equal("Shared (1)", (await service.GetProjectAsync(sameLocation))!.Name);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProjectAsync(inFolder,
            new("Shared", "<move />", null, 0, "")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProjectAsync(sameLocation,
            new("Shared", "<rename />", null, 0)));
        context.Projects.Add(new SimpleXflow.Domain.Projects.FlowProject(database.TenantA, "Shared", "<invalid />") { WorkspaceProjectId = project });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task OverviewRename_UsesListedRevisionAndPreservesSavedContentAndFolder()
    {
        var (_, project, _) = await ArrangeAsync("Editor");
        await using var context = database.CreateContext(database.TenantB, guest);
        var service = Service(context, database.TenantB, guest);
        var id = await service.CreateProjectAsync(new("Original", "<diagram />", "<logic />", project, "Design"));
        await service.CreateProjectAsync(new("Taken", "<other />", WorkspaceProjectId: project, FolderPath: "Design"));
        var listed = (await service.GetProjectsAsync()).Single(row => row.Id == id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RenameProjectAsync(id, "Taken", listed.Revision));
        var revision = await service.RenameProjectAsync(id, "  Renamed  ", listed.Revision);
        Assert.Equal(listed.Revision + 1, revision);
        Assert.Equal(revision, await service.RenameProjectAsync(id, "Renamed", revision));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RenameProjectAsync(id, "Stale", listed.Revision));
        var refreshed = (await service.GetProjectsAsync()).Single(row => row.Id == id);
        Assert.Equal(("Renamed", revision), (refreshed.Name, refreshed.Revision));
        var saved = (await service.GetProjectAsync(id))!;
        Assert.Equal(("Design", "<diagram />", "<logic />"), (saved.FolderPath, saved.BpmnXml, saved.LogicXml));
        Assert.Equal(new[] { "Renamed", "Created" }, (await service.GetVersionsAsync(id)).Select(version => version.Label));

        await using var adminContext = database.CreateContext(database.TenantA, owner);
        var admin = Service(adminContext, database.TenantA, owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DeleteProjectAsync(id, listed.Revision));
        await admin.DeleteProjectAsync(id, refreshed.Revision);
        Assert.Null(await service.GetProjectAsync(id));
    }

    [Fact]
    public async Task MoveProject_BetweenProjectsAsEditor_PreservesWorkPackagesAndRejectsStaleRevisions()
    {
        var (workspace, source, id) = await ArrangeAsync();
        await using var ownerContext = database.CreateContext(database.TenantA, owner);
        var ownerWorkspaces = new WorkspaceService(ownerContext, new TestTenantContext(database.TenantA, owner));
        var target = await ownerWorkspaces.CreateProjectAsync(workspace, "Other");
        var package = await ownerWorkspaces.CreateWorkPackageAsync(workspace, new("Review", guest, null, ModelId: id));
        await using var context = database.CreateContext(database.TenantB, guest);
        var editor = Service(context, database.TenantB, guest);
        var revision = await editor.MoveProjectAsync(id, target, " / Sales / Orders ", 0);
        Assert.Equal(revision, await editor.MoveProjectAsync(id, target, "Sales/Orders", revision));
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.MoveProjectAsync(id, source, "", 0));
        var saved = (await editor.GetProjectAsync(id))!;
        Assert.Equal((target, "Sales/Orders", 1L), (saved.WorkspaceProjectId, saved.FolderPath, saved.Revision));
        Assert.Equal(id, (await context.WorkPackages.AsNoTracking().SingleAsync(item => item.Id == package)).ModelId);
        Assert.Equal(new[] { "Moved", "Created" }, (await editor.GetVersionsAsync(id)).Select(version => version.Label));
    }

    [Fact]
    public async Task MoveProject_TransfersOwnershipAndHistoryAcrossOrganizations_AndKeepsTasksAtSource()
    {
        var (sourceWorkspace, _, id) = await ArrangeAsync("Admin");
        await using var source = database.CreateContext(database.TenantA, owner);
        var sourceService = Service(source, database.TenantA, owner);
        var sourceWorkspaces = new WorkspaceService(source, new TestTenantContext(database.TenantA, owner));
        var package = await sourceWorkspaces.CreateWorkPackageAsync(sourceWorkspace, new("Review", owner, null, ModelId: id));
        var baseline = await sourceService.CreateVersionAsync(id, "Baseline");
        var revision = await sourceService.UpdateProjectAsync(id, new("Shared", "<edited />", "<logic />", 0));
        var attachment = new SimpleXflow.Domain.Projects.ProjectAttachment(database.TenantA, id, "data.txt", "text/plain", [1, 2]);
        source.ProjectAttachments.Add(attachment);
        await source.SaveChangesAsync();
        await sourceService.HeartbeatAsync(id);

        await using var destination = database.CreateContext(database.TenantB, guest);
        var guestService = Service(destination, database.TenantB, guest);
        var guestWorkspaces = new WorkspaceService(destination, new TestTenantContext(database.TenantB, guest));
        var workspace = await guestWorkspaces.CreateWorkspaceAsync("Destination");
        var target = await guestWorkspaces.CreateProjectAsync(workspace, "Target");
        var collision = await guestService.CreateProjectAsync(new("Shared", "<other />", WorkspaceProjectId: target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestService.MoveProjectAsync(id, target, "", revision));
        Assert.Equal(id, (await destination.WorkPackages.AsNoTracking().SingleAsync(item => item.Id == package)).ModelId);
        Assert.Single(await destination.ModelEditingPresences.AsNoTracking().ToListAsync());
        await guestService.DeleteProjectAsync(collision, 0);

        var moved = await guestService.MoveProjectAsync(id, target, "", revision);
        var saved = (await guestService.GetProjectAsync(id))!;
        Assert.Equal((id, target, "<edited />", "<logic />", revision + 1), (saved.Id, saved.WorkspaceProjectId, saved.BpmnXml, saved.LogicXml, moved));
        Assert.Equal(database.TenantB, (await destination.Projects.AsNoTracking().SingleAsync()).TenantId);
        var versions = await destination.ProjectVersions.AsNoTracking().Where(item => item.FlowProjectId == id).ToListAsync();
        Assert.All(versions, version => Assert.Equal(database.TenantB, version.TenantId));
        Assert.Contains(versions, version => version.Id == baseline && version.BpmnXml == "<original />");
        var file = await destination.ProjectAttachments.AsNoTracking().SingleAsync(item => item.Id == attachment.Id);
        Assert.Equal(database.TenantB, file.TenantId);
        Assert.Equal(attachment.Content, file.Content);
        var task = Assert.Single((await sourceWorkspaces.GetWorkspaceAsync(sourceWorkspace))!.WorkPackages);
        Assert.Equal((package, "Review", owner), (task.Id, task.Title, task.AssigneeUserId));
        Assert.Null(task.ModelId);
        Assert.Empty((await guestWorkspaces.GetWorkspaceAsync(workspace))!.WorkPackages);
        Assert.Empty(await destination.ModelEditingPresences.AsNoTracking().ToListAsync());
        Assert.Null(await sourceService.GetProjectAsync(id));
        Assert.Empty(await source.ProjectAttachments.AsNoTracking().ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => sourceService.RenameProjectAsync(id, "Forbidden", moved));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sourceService.CreateVersionAsync(id, "Old workspace"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sourceService.ReleaseVersionAsync(id, baseline));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sourceService.HeartbeatAsync(id));
    }

    [Theory]
    [InlineData("Editor", "Editor")]
    [InlineData("Admin", "Viewer")]
    [InlineData("Admin", null)]
    public async Task MoveProject_RequiresSourceManagementAndDestinationEditForWorkspaceChanges(string sourceRole, string? targetRole)
    {
        var (_, sourceProject, id) = await ArrangeAsync(sourceRole);
        await using var ownerContext = database.CreateContext(database.TenantA, owner);
        var workspaces = new WorkspaceService(ownerContext, new TestTenantContext(database.TenantA, owner));
        var workspace = await workspaces.CreateWorkspaceAsync("Destination");
        var target = await workspaces.CreateProjectAsync(workspace, "Target");
        if (targetRole is not null)
        {
            ownerContext.WorkspaceMembers.Add(new() { WorkspaceId = workspace, UserId = guest, Role = targetRole });
            await ownerContext.SaveChangesAsync();
        }
        await using var guestContext = database.CreateContext(database.TenantB, guest);
        var service = Service(guestContext, database.TenantB, guest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveProjectAsync(id, target, "", 0));
        Assert.Equal(sourceProject, (await service.GetProjectAsync(id))!.WorkspaceProjectId);
        Assert.Single(await service.GetVersionsAsync(id));
    }

    [Fact]
    public async Task ApplyTemplate_ResolvesFolderCollisionAndPreservesModelsAndHistoryOnRetryOrRejection()
    {
        var (_, project, model) = await ArrangeAsync("Viewer");
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var sample = ProjectSamples.Find("poster-hospital-er")!;
        var neighbor = await service.CreateProjectAsync(new(sample.Name, "<neighbor />", WorkspaceProjectId: project));
        var originalNeighbor = await service.GetProjectAsync(neighbor);

        var applied = await service.ApplyTemplateAsync(model, sample, 0);
        Assert.Equal(($"{sample.Name} (1)", 1L), applied);
        Assert.Equal(applied, await service.ApplyTemplateAsync(model, sample, applied.Revision));

        var otherSample = ProjectSamples.Find("paper-mm1-queue")!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyTemplateAsync(model, otherSample, 0));
        await using var viewerContext = database.CreateContext(database.TenantB, guest);
        var viewer = Service(viewerContext, database.TenantB, guest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewer.ApplyTemplateAsync(model, otherSample, applied.Revision));

        var saved = (await service.GetProjectAsync(model))!;
        Assert.Equal(applied, (saved.Name, saved.Revision));
        Assert.Equal(sample.BpmnXml.Trim(), saved.BpmnXml);
        Assert.Equal(sample.LogicXml!.Trim(), saved.LogicXml);
        Assert.Equal(originalNeighbor, await service.GetProjectAsync(neighbor));
        Assert.Single(await service.GetVersionsAsync(neighbor));
        var history = await context.ProjectVersions.AsNoTracking().Where(version => version.FlowProjectId == model)
            .OrderBy(version => version.VersionNumber).ToListAsync();
        Assert.Collection(history,
            original => Assert.Equal(("Shared", "<original />"), (original.Name, original.BpmnXml)),
            replacement => Assert.Equal((saved.Name, saved.BpmnXml, saved.LogicXml), (replacement.Name, replacement.BpmnXml, replacement.LogicXml)));
    }

    [Fact]
    public async Task Viewer_CannotMutateHistory_AndIsNotAdvertisedAsAnEditor()
    {
        var (_, _, model) = await ArrangeAsync("Viewer");
        await using var ownerContext = database.CreateContext(database.TenantA, owner);
        var ownerService = Service(ownerContext, database.TenantA, owner);
        var version = Assert.Single(await ownerService.GetVersionsAsync(model));
        await ownerService.HeartbeatAsync(model);
        await using var viewerContext = database.CreateContext(database.TenantB, guest);
        var viewerService = Service(viewerContext, database.TenantB, guest);

        Assert.Equal(owner, Assert.Single(await viewerService.HeartbeatAsync(model)).UserId);
        Assert.Equal(version.Id, Assert.Single(await viewerService.GetVersionsAsync(model)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewerService.CreateVersionAsync(model, "Unauthorized"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewerService.RestoreVersionAsync(model, version.Id, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewerService.ReleaseVersionAsync(model, version.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewerService.UndoProjectAsync(model));

        await using var verification = database.CreateContext();
        Assert.Equal(owner, Assert.Single(await verification.ModelEditingPresences.ToListAsync()).UserId);
        Assert.Null(Assert.Single(await verification.ProjectVersions.ToListAsync()).ReleasedUtc);
        Assert.Equal("<original />", (await ownerService.GetProjectAsync(model))!.BpmnXml);
    }

    [Fact]
    public async Task RoleDowngrade_IsEnforcedOnAnAlreadyOpenCircuit()
    {
        var (workspace, _, model) = await ArrangeAsync();
        await using var guestContext = database.CreateContext(database.TenantB, guest);
        var guestService = Service(guestContext, database.TenantB, guest);
        Assert.True((await guestService.GetProjectAsync(model))!.CanEdit);
        await using (var ownerContext = database.CreateContext(database.TenantA, owner))
            await new WorkspaceService(ownerContext, new TestTenantContext(database.TenantA, owner))
                .SetMemberRoleAsync(workspace, guest, "Viewer");

        Assert.False((await guestService.GetProjectAsync(model))!.CanEdit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestService.UpdateProjectAsync(model, new("Unauthorized", "<changed />", null, 0)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestService.CreateVersionAsync(model, "Unauthorized"));
        Assert.Single(await guestService.GetVersionsAsync(model));
        Assert.Equal("<original />", (await guestService.GetProjectAsync(model))!.BpmnXml);
    }

    [Fact]
    public async Task UnchangedAutosave_DoesNotAdvanceRevisionOrCreateHistory()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var before = (await service.GetProjectAsync(model))!;

        Assert.Equal(before.Revision, await service.UpdateProjectAsync(model,
            new(" Shared ", "  <original />  ", "  ", before.Revision)));

        Assert.Equal(before, await service.GetProjectAsync(model));
        Assert.Single(await service.GetVersionsAsync(model));
    }

    [Fact]
    public async Task PlannedRelease_IsAnImmutableSnapshot_AndReleaseIsIdempotent()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        const string originalLogic = "{\"Task_1\":\"<logic-original />\"}";
        await service.UpdateProjectAsync(model, new("Reviewed", "<reviewed />", originalLogic, 0));
        var planned = DateTimeOffset.UtcNow.AddDays(7);
        var versionId = await service.CreateVersionAsync(model, "Release 1", planned);
        await service.UpdateProjectAsync(model, new("New draft", "<draft />", "<draft-logic />", 1));
        await service.ReleaseVersionAsync(model, versionId);
        var released = (await service.GetVersionsAsync(model)).Single(item => item.Id == versionId);
        await service.ReleaseVersionAsync(model, versionId);

        Assert.Equal(released, (await service.GetVersionsAsync(model)).Single(item => item.Id == versionId));
        Assert.Equal(planned, released.PlannedReleaseUtc);
        Assert.Equal("owner@example.test", released.CreatedBy);
        Assert.Equal("owner@example.test", released.ReleasedBy);
        Assert.NotNull(released.ReleasedUtc);
        Assert.Equal("<draft />", (await service.GetProjectAsync(model))!.BpmnXml);
        Assert.Equal(3, await service.RestoreVersionAsync(model, versionId, 2));
        var restored = (await service.GetProjectAsync(model))!;
        Assert.Equal("Reviewed", restored.Name);
        Assert.Equal("<reviewed />", restored.BpmnXml);
        Assert.Equal(originalLogic, restored.LogicXml);
        Assert.Equal(5, (await service.GetVersionsAsync(model)).Count);
    }

    [Fact]
    public async Task RestoreAndRelease_RejectVersionsFromAnotherModelAndStaleRevisions()
    {
        var (_, project, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        var ownVersion = Assert.Single(await service.GetVersionsAsync(model));
        var other = await service.CreateProjectAsync(new("Other", "<other />", WorkspaceProjectId: project));
        var otherVersion = Assert.Single(await service.GetVersionsAsync(other));
        await service.UpdateProjectAsync(model, new("Shared", "<latest />", null, 0));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreVersionAsync(model, ownVersion.Id, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreVersionAsync(model, otherVersion.Id, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReleaseVersionAsync(model, otherVersion.Id));

        Assert.Equal("<latest />", (await service.GetProjectAsync(model))!.BpmnXml);
        Assert.Equal(2, (await service.GetVersionsAsync(model)).Count);
        Assert.Null(Assert.Single(await service.GetVersionsAsync(other)).ReleasedUtc);
    }

    [Fact]
    public async Task CancelledOperation_DoesNotWriteOrBlockLaterRequests()
    {
        var (_, _, model) = await ArrangeAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var service = Service(context, database.TenantA, owner);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.UpdateProjectAsync(model,
            new("Cancelled", "<cancelled />", null, 0), cancellation.Token));

        Assert.Equal("<original />", (await service.GetProjectAsync(model))!.BpmnXml);
        Assert.Equal(1, await service.UpdateProjectAsync(model, new("Saved", "<saved />", null, 0)));
        Assert.Equal(2, (await service.GetVersionsAsync(model)).Count);
    }

    [Fact]
    public async Task Duplicate_CopiesModelAndAttachmentsInFolderWithIndependentHistory()
    {
        var (_, project, model) = await ArrangeAsync();
        await using var ownerContext = database.CreateContext(database.TenantA, owner);
        var ownerService = Service(ownerContext, database.TenantA, owner);
        var revision = await ownerService.UpdateProjectAsync(model, new("Shared", "<architecture />", "<logic />", 0, "Nested/Folder"));
        ownerContext.ProjectAttachments.Add(new(database.TenantA, model, "notes.txt", "text/plain", [1, 2, 3]));
        ownerContext.ProjectAttachments.Add(new(database.TenantA, model, "empty.bin", "application/octet-stream", []));
        await ownerContext.SaveChangesAsync();
        await using var guestContext = database.CreateContext(database.TenantB, guest);
        var editor = Service(guestContext, database.TenantB, guest);

        var copyId = await editor.DuplicateProjectAsync(model, revision);
        var copy = (await editor.GetProjectAsync(copyId))!;
        Assert.NotEqual(model, copy.Id);
        Assert.Equal(("Shared (copy)", project, "Nested/Folder"), (copy.Name, copy.WorkspaceProjectId, copy.FolderPath));
        Assert.Equal(("<architecture />", "<logic />", 0L, "guest@example.test"), (copy.BpmnXml, copy.LogicXml, copy.Revision, copy.LastEditedBy));
        Assert.Equal("Created", Assert.Single(await editor.GetVersionsAsync(copyId)).Label);
        Assert.Equal(2, (await ownerService.GetVersionsAsync(model)).Count);
        var originalFiles = await guestContext.ProjectAttachments.Where(a => a.ProjectId == model).OrderBy(a => a.FileName).ToListAsync();
        var copiedFiles = await guestContext.ProjectAttachments.Where(a => a.ProjectId == copyId).OrderBy(a => a.FileName).ToListAsync();
        Assert.Equal(2, copiedFiles.Count);
        foreach (var (original, copied) in originalFiles.Zip(copiedFiles))
        {
            Assert.NotEqual(original.Id, copied.Id);
            Assert.Equal((original.FileName, original.ContentType, original.TenantId), (copied.FileName, copied.ContentType, copied.TenantId));
            Assert.Equal(original.Content, copied.Content);
        }
        var nextCopy = await editor.DuplicateProjectAsync(model, revision);
        Assert.Equal("Shared (copy) (1)", (await editor.GetProjectAsync(nextCopy))!.Name);
        await ownerService.DeleteProjectAsync(model, revision);
        Assert.Equal(2, await guestContext.ProjectAttachments.CountAsync(a => a.ProjectId == copyId));
    }

    [Fact]
    public async Task Duplicate_RejectsStaleVersionsAndViewOnlyMembers()
    {
        var (_, _, model) = await ArrangeAsync("Viewer");
        await using var viewerContext = database.CreateContext(database.TenantB, guest);
        var viewer = Service(viewerContext, database.TenantB, guest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewer.DuplicateProjectAsync(model, 0));
        await using var ownerContext = database.CreateContext(database.TenantA, owner);
        var editor = Service(ownerContext, database.TenantA, owner);
        await editor.RenameProjectAsync(model, "Latest", 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.DuplicateProjectAsync(model, 0));
        Assert.Single(await editor.GetProjectsAsync());
    }

    private async Task<(Guid Workspace, Guid Project, Guid Model)> ArrangeAsync(string role = "Editor")
    {
        await SeedUsersAsync();
        await using var context = database.CreateContext(database.TenantA, owner);
        var workspaces = new WorkspaceService(context, new TestTenantContext(database.TenantA, owner));
        var workspace = await workspaces.CreateWorkspaceAsync("Team");
        context.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = workspace, UserId = guest, Role = role });
        await context.SaveChangesAsync();
        var project = await workspaces.CreateProjectAsync(workspace, "Project");
        var model = await Service(context, database.TenantA, owner).CreateProjectAsync(new("Shared", "<original />", WorkspaceProjectId: project));
        return (workspace, project, model);
    }

    private async Task SeedUsersAsync()
    {
        await using var context = database.CreateContext();
        context.Users.AddRange(User(owner, database.TenantA), User(guest, database.TenantB));
        await context.SaveChangesAsync();
    }

    private static ApplicationUser User(string id, Guid tenantId) => new()
    {
        Id = id, UserName = id + "@example.test", Email = id + "@example.test", NormalizedEmail = (id + "@example.test").ToUpperInvariant(),
        NormalizedUserName = (id + "@example.test").ToUpperInvariant(), TenantId = tenantId, EmailConfirmed = true
    };
    private static FlowProjectService Service(ApplicationDbContext context, Guid tenant, string user) => new(context, new TestTenantContext(tenant, user));
    public void Dispose() => database.Dispose();
}
