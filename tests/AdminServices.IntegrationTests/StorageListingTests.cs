using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace AdminServices.IntegrationTests;

/// <summary>
/// The folder tree, the folder contents and the document list are projected in the query:
/// they keep their counts and metadata but never carry the file contents (only GET /{id} and /download do)
/// </summary>
public class StorageListingTests : IClassFixture<NotesApiFactory>
{
    private readonly NotesApiFactory _factory;

    public StorageListingTests(NotesApiFactory factory) => _factory = factory;

    private sealed record TreeNode(Guid Id, string Name, int DocumentCount, List<TreeNode> Children);
    private sealed record FolderSummary(Guid Id, string Name, int ChildFolderCount, int DocumentCount);
    private sealed record Contents(Guid? FolderId, string FolderName, List<FolderSummary> SubFolders, List<DocumentItem> Documents);
    private sealed record Detail(Guid Id, string FileName, string FileDataBase64);

    private static async Task<Guid> CreateFolderAsync(HttpClient api, string name, Guid? parent = null)
    {
        var res = await api.PostAsJsonAsync("/api/local-storage/folders", new { name, parentFolderId = parent });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await res.ReadAsync<Api<Guid>>()).Data;
    }

    private static async Task<Guid> UploadAsync(HttpClient api, string name, string text, Guid? folder = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", name);
        var url = folder is null ? "/api/local-storage/upload" : $"/api/local-storage/upload?folderId={folder}";
        var res = await api.PostAsync(url, form);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await res.ReadAsync<Api<DocumentItem>>()).Data!.Id;
    }

    [Fact]
    public async Task Listings_keep_counts_and_metadata_without_file_contents()
    {
        var ana = await _factory.SignInAsync("ana-listados");

        var a = await CreateFolderAsync(ana, "A");
        var b = await CreateFolderAsync(ana, "B", a);
        var c = await CreateFolderAsync(ana, "C");
        var enRaiz = await UploadAsync(ana, "raiz.txt", "contenido en la raiz");
        var z = await UploadAsync(ana, "z.txt", "zeta", a);
        var m = await UploadAsync(ana, "m.txt", "eme", a);
        var enB = await UploadAsync(ana, "b.txt", "be", b);

        // Root contents: only its own document, subfolders with their counts
        var rootRaw = await ana.GetStringAsync("/api/local-storage/folders/contents");
        rootRaw.Should().NotContain("fileDataBase64").And.NotContain("Y29udGVuaWRv");
        var root = (await ana.GetFromJsonAsync<Api<Contents>>("/api/local-storage/folders/contents"))!.Data!;
        root.Documents.Select(d => d.Id).Should().Equal(enRaiz);
        root.SubFolders.Select(f => (f.Id, f.ChildFolderCount, f.DocumentCount)).Should().Equal((a, 1, 2), (c, 0, 0));

        // Folder A: documents sorted by name, subfolder B with one document
        var inA = (await ana.GetFromJsonAsync<Api<Contents>>($"/api/local-storage/folders/contents?folderId={a}"))!.Data!;
        inA.FolderName.Should().Be("A");
        inA.Documents.Select(d => (d.Id, d.FileName)).Should().Equal((m, "m.txt"), (z, "z.txt"));
        inA.SubFolders.Should().ContainSingle().Which.Should().Be(new FolderSummary(b, "B", 0, 1));

        // Tree with document counts per folder
        var treeRaw = await ana.GetStringAsync("/api/local-storage/folders/tree");
        treeRaw.Should().NotContain("fileDataBase64");
        var tree = (await ana.GetFromJsonAsync<Api<List<TreeNode>>>("/api/local-storage/folders/tree"))!.Data!;
        tree.Select(n => (n.Id, n.DocumentCount)).Should().Equal((a, 2), (c, 0));
        tree[0].Children.Select(n => (n.Id, n.DocumentCount)).Should().Equal((b, 1));

        // Document list: metadata of every document, no contents
        var listRaw = await ana.GetStringAsync("/api/local-storage");
        listRaw.Should().NotContain("fileDataBase64");
        (await ana.GetFromJsonAsync<Api<List<DocumentItem>>>("/api/local-storage"))!.Data!
            .Select(d => d.Id).Should().BeEquivalentTo(new[] { enRaiz, z, m, enB });

        // A single document still brings its contents
        var detail = (await ana.GetFromJsonAsync<Api<Detail>>($"/api/local-storage/{enRaiz}"))!.Data!;
        Convert.FromBase64String(detail.FileDataBase64).Should().Equal(System.Text.Encoding.UTF8.GetBytes("contenido en la raiz"));

        // Deleting A removes A, B and their three documents; the rest stays
        (await ana.DeleteAsync($"/api/local-storage/folders/{a}")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var gone in new[] { z, m, enB })
            (await ana.GetAsync($"/api/local-storage/{gone}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ana.GetAsync($"/api/local-storage/{enRaiz}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var after = (await ana.GetFromJsonAsync<Api<Contents>>("/api/local-storage/folders/contents"))!.Data!;
        after.SubFolders.Select(f => f.Id).Should().Equal(c);
        after.Documents.Select(d => d.Id).Should().Equal(enRaiz);
    }
}
