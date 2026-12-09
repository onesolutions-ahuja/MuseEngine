using Platform.DataResolver;
using Platform.Modules.Metadata;

namespace Platform.Tests;

/// <summary>
/// The Data Resolver's SQL building, without a database: a resolved
/// path in, the exact SQL and parameters out. The metadata walk and
/// permission checks need Postgres and are covered by
/// DataResolverDbTests.
/// </summary>
public sealed class DataResolverTests
{
    private static ObjectDefinition Obj(string apiName) =>
        new(Guid.NewGuid(), apiName, apiName, IsSystem: false, IsDeletable: true, NameFieldId: null);

    private static FieldDefinition Field(ObjectDefinition obj, string apiName, string type, string storageKey, Guid? lookupObjectId = null) =>
        new(Guid.NewGuid(), obj.Id, apiName, apiName, type, storageKey,
            Required: false, IsUnique: false, Indexed: false, lookupObjectId, PicklistValues: [], IsSecret: false);

    private static ResolvedPath PathFor(
        string raw, ObjectDefinition root, IReadOnlyList<ResolvedStep> steps,
        FieldDefinition? leafField, ObjectDefinition leafObject, bool isTenant = false) =>
        new(AtPathParser.Parse(raw), steps, root, leafField, leafObject, isTenant, Credential: null);

    [Fact]
    public void SingleValue_ScalarField_SelectsJsonValue()
    {
        var sale = Obj("sale");
        var total = Field(sale, "total", "number", "f_total");
        var path = PathFor("@sale.total", sale, [new ResolvedStep(sale, total, null)], total, sale);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(
            "SELECT (r0.data->>'f_total')::numeric FROM records r0 " +
            "WHERE r0.id = @record_id AND r0.object_id = @object_id AND r0.tenant_id = @tenant_id AND NOT r0.is_deleted",
            query.Sql);
        Assert.Equal(["record_id", "object_id", "tenant_id"], query.Parameters.Select(p => p.Name));
    }

    [Fact]
    public void SingleValue_TextField_HasNoCast()
    {
        var sale = Obj("sale");
        var name = Field(sale, "name", "text", "f_name");
        var path = PathFor("@sale.name", sale, [new ResolvedStep(sale, name, null)], name, sale);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.StartsWith("SELECT r0.data->>'f_name' FROM records r0", query.Sql);
    }

    [Fact]
    public void SingleValue_BooleanField_CastsToBoolean()
    {
        var sale = Obj("sale");
        var paid = Field(sale, "paid", "boolean", "f_paid");
        var path = PathFor("@sale.paid", sale, [new ResolvedStep(sale, paid, null)], paid, sale);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.StartsWith("SELECT (r0.data->>'f_paid')::boolean FROM records r0", query.Sql);
    }

    [Fact]
    public void SingleValue_LookupChain_JoinsEachHop()
    {
        var sale = Obj("sale");
        var item = Obj("item");
        var itemField = Field(sale, "item", "lookup", "f_item", item.Id);
        var category = Field(item, "categoryname", "text", "f_cat");
        var path = PathFor("@sale.item.categoryname", sale,
            [new ResolvedStep(sale, itemField, item), new ResolvedStep(item, category, null)],
            category, item);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(
            "SELECT r1.data->>'f_cat' FROM records r0 " +
            "JOIN records r1 ON r1.id = (r0.data->>'f_item')::uuid AND r1.tenant_id = @tenant_id AND NOT r1.is_deleted " +
            "WHERE r0.id = @record_id AND r0.object_id = @object_id AND r0.tenant_id = @tenant_id AND NOT r0.is_deleted",
            query.Sql);
    }

    [Fact]
    public void SingleValue_LookupLeaf_ReturnsTargetRecordId()
    {
        var sale = Obj("sale");
        var item = Obj("item");
        var itemField = Field(sale, "item", "lookup", "f_item", item.Id);
        var path = PathFor("@sale.item", sale, [new ResolvedStep(sale, itemField, item)], itemField, item);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.StartsWith("SELECT r1.id FROM records r0 JOIN records r1 ", query.Sql);
    }

    [Fact]
    public void SingleValue_RootOnly_ReturnsRecordId()
    {
        var sale = Obj("sale");
        var path = PathFor("@sale", sale, [], null, sale);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.StartsWith("SELECT r0.id FROM records r0 WHERE", query.Sql);
        Assert.DoesNotContain("JOIN", query.Sql);
    }

    [Fact]
    public void SingleValue_TenantPath_ReadsTenantRecord()
    {
        var tenant = Obj("tenant");
        var logo = Field(tenant, "logo", "url", "f_logo");
        var path = PathFor("@tenant.logo", tenant, [new ResolvedStep(tenant, logo, null)], logo, tenant, isTenant: true);

        var query = DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid());

        Assert.StartsWith("SELECT r0.data->>'f_logo' FROM records r0 WHERE", query.Sql);
    }

    [Fact]
    public void SingleValue_CredentialPath_IsRefused()
    {
        var credential = new ResolvedCredential(Guid.NewGuid(), "uber", "Uber", "api_key", "https://api.uber.com");
        var path = new ResolvedPath(AtPathParser.Parse("@credential.uber"), [], null, null, null, IsTenant: false, credential);

        Assert.Throws<DataResolverException>(() =>
            DataResolverSql.BuildSingleValueSql(path, Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public void ListQuery_ProjectsLeaf_AsValue_NewestFirst()
    {
        var sale = Obj("sale");
        var item = Obj("item");
        var itemField = Field(sale, "item", "lookup", "f_item", item.Id);
        var category = Field(item, "categoryname", "text", "f_cat");
        var path = PathFor("@sale.item.categoryname", sale,
            [new ResolvedStep(sale, itemField, item), new ResolvedStep(item, category, null)],
            category, item);

        var query = DataResolverSql.BuildListSql(path, Guid.NewGuid(), limit: 10, offset: 20);

        Assert.Equal(
            "SELECT r0.id AS id, r0.name AS name, r1.data->>'f_cat' AS value FROM records r0 " +
            "JOIN records r1 ON r1.id = (r0.data->>'f_item')::uuid AND r1.tenant_id = @tenant_id AND NOT r1.is_deleted " +
            "WHERE r0.object_id = @object_id AND r0.tenant_id = @tenant_id AND NOT r0.is_deleted " +
            "ORDER BY r0.created_at DESC LIMIT @limit OFFSET @offset",
            query.Sql);
        Assert.Equal(10, query.Parameters.Single(p => p.Name == "limit").Value);
        Assert.Equal(20, query.Parameters.Single(p => p.Name == "offset").Value);
    }

    [Fact]
    public void ListQuery_RootOnly_ListsRecords_WithIdAsValue()
    {
        var sale = Obj("sale");
        var path = PathFor("@sale", sale, [], null, sale);

        var query = DataResolverSql.BuildListSql(path, Guid.NewGuid(), limit: 20, offset: 0);

        Assert.StartsWith("SELECT r0.id AS id, r0.name AS name, r0.id AS value FROM records r0 WHERE", query.Sql);
    }

    [Fact]
    public void ListQuery_CredentialPath_IsRefused()
    {
        var credential = new ResolvedCredential(Guid.NewGuid(), "uber", "Uber", "api_key", "https://api.uber.com");
        var path = new ResolvedPath(AtPathParser.Parse("@credential.uber"), [], null, null, null, IsTenant: false, credential);

        Assert.Throws<DataResolverException>(() =>
            DataResolverSql.BuildListSql(path, Guid.NewGuid(), limit: 20, offset: 0));
    }

    [Fact]
    public void MultiValue_ThreePathsOnSameObject_OneQueryWithInClause()
    {
        var sale = Obj("sale");
        var total = Field(sale, "total", "number", "f_total");
        var name = Field(sale, "name", "text", "f_name");
        var item = Obj("item");
        var itemField = Field(sale, "item", "lookup", "f_item", item.Id);
        var category = Field(item, "categoryname", "text", "f_cat");
        var p1 = PathFor("@sale.total", sale, [new ResolvedStep(sale, total, null)], total, sale);
        var p2 = PathFor("@sale.name", sale, [new ResolvedStep(sale, name, null)], name, sale);
        var p3 = PathFor("@sale.item.categoryname", sale,
            [new ResolvedStep(sale, itemField, item), new ResolvedStep(item, category, null)],
            category, item);
        var recordId = Guid.NewGuid();

        var query = DataResolverSql.BuildMultiValueSql([p1, p2, p3], Guid.NewGuid(), [recordId]);

        // One SELECT for the whole page, not one per path.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(query.Sql, "SELECT"));
        Assert.Contains("r0.id = ANY(@record_ids)", query.Sql);
        Assert.Contains("(r0.data->>'f_total')::numeric AS v0", query.Sql);
        Assert.Contains("r0.data->>'f_name' AS v1", query.Sql);
        Assert.Contains("p2r1.data->>'f_cat' AS v2", query.Sql);
        Assert.Contains("JOIN records p2r1 ON p2r1.id = (r0.data->>'f_item')::uuid", query.Sql);
        var recordIds = Assert.IsType<Guid[]>(query.Parameters.Single(p => p.Name == "record_ids").Value);
        Assert.Equal([recordId], recordIds);
    }

    [Fact]
    public void MultiValue_LookupLeaf_ReturnsTargetRecordId()
    {
        var sale = Obj("sale");
        var item = Obj("item");
        var itemField = Field(sale, "item", "lookup", "f_item", item.Id);
        var path = PathFor("@sale.item", sale, [new ResolvedStep(sale, itemField, item)], itemField, item);

        var query = DataResolverSql.BuildMultiValueSql([path], Guid.NewGuid(), [Guid.NewGuid()]);

        Assert.Contains("p0r1.id AS v0", query.Sql);
    }

    [Fact]
    public void MultiValue_DifferentRootObjects_AreRefused()
    {
        var sale = Obj("sale");
        var total = Field(sale, "total", "number", "f_total");
        var other = Obj("other");
        var note = Field(other, "note", "text", "f_note");
        var p1 = PathFor("@sale.total", sale, [new ResolvedStep(sale, total, null)], total, sale);
        var p2 = PathFor("@other.note", other, [new ResolvedStep(other, note, null)], note, other);

        Assert.Throws<DataResolverException>(() =>
            DataResolverSql.BuildMultiValueSql([p1, p2], Guid.NewGuid(), [Guid.NewGuid()]));
    }

    [Fact]
    public void MultiValue_CredentialPath_AndNoPaths_AndNoRecords_AreRefused()
    {
        var sale = Obj("sale");
        var total = Field(sale, "total", "number", "f_total");
        var path = PathFor("@sale.total", sale, [new ResolvedStep(sale, total, null)], total, sale);
        var credential = new ResolvedCredential(Guid.NewGuid(), "uber", "Uber", "api_key", "https://api.uber.com");
        var credentialPath = new ResolvedPath(AtPathParser.Parse("@credential.uber"), [], null, null, null, IsTenant: false, credential);

        Assert.Throws<DataResolverException>(() =>
            DataResolverSql.BuildMultiValueSql([credentialPath], Guid.NewGuid(), [Guid.NewGuid()]));
        Assert.Throws<DataResolverException>(() =>
            DataResolverSql.BuildMultiValueSql([], Guid.NewGuid(), [Guid.NewGuid()]));
        Assert.Throws<DataResolverException>(() =>
            DataResolverSql.BuildMultiValueSql([path], Guid.NewGuid(), []));
    }
}
