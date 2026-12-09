using Platform.Modules.Studio;

namespace Platform.Tests;

/// <summary>
/// The two app builders the publisher chooses between: the real
/// `dotnet build` (DotNetAppBuilder) when dotnet is installed, and the
/// structural check (StructuralAppBuilder) where it is not. The
/// structural check is a fallback, not proof the generated C# compiles.
/// </summary>
public sealed class AppBuildersTests
{
    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "museengine-builders-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DotNet_Builder_Refuses_Folder_With_No_Project()
    {
        var root = TempRoot();
        try
        {
            var versionDirectory = Path.Combine(root, "till", "v1");
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, "app.json"), "{}");

            var result = await new DotNetAppBuilder().BuildAsync(versionDirectory);

            Assert.False(result.Success);
            Assert.Contains("No .csproj", result.Detail);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task DotNet_Availability_Check_Never_Throws()
    {
        // Just the probe: true where dotnet is installed, false where
        // it is not. Either answer is fine — the publisher falls back
        // to the structural check when it is false.
        var available = await DotNetAppBuilder.IsAvailableAsync();
        Assert.True(available == true || available == false);
    }

    [Fact]
    public async Task DotNet_Builder_Builds_A_Real_Project_And_Rejects_Broken_Code()
    {
        if (!await DotNetAppBuilder.IsAvailableAsync())
        {
            // No dotnet on this machine: the real build cannot run
            // here, and the publisher would fall back to the structural
            // check. CI (and a developer PC) has dotnet, so this runs
            // there.
            return;
        }

        var root = TempRoot();
        try
        {
            var goodDirectory = Path.Combine(root, "good", "v1");
            Directory.CreateDirectory(goodDirectory);
            File.WriteAllText(Path.Combine(goodDirectory, "app.json"), "{}");
            File.WriteAllText(Path.Combine(goodDirectory, "GoodApp.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                "  <PropertyGroup>\n" +
                "    <TargetFramework>net10.0</TargetFramework>\n" +
                "    <AssemblyName>GoodApp</AssemblyName>\n" +
                "    <Nullable>enable</Nullable>\n" +
                "    <ImplicitUsings>enable</ImplicitUsings>\n" +
                "  </PropertyGroup>\n" +
                "</Project>\n");
            File.WriteAllText(Path.Combine(goodDirectory, "Hello.cs"),
                "namespace GeneratedApp;\n\npublic sealed class Hello\n{\n    public string Name => \"Hello\";\n}\n");

            var good = await new DotNetAppBuilder().BuildAsync(goodDirectory);
            Assert.True(good.Success, good.Detail);
            Assert.True(File.Exists(Path.Combine(goodDirectory, "bin", "Release", "net10.0", "GoodApp.dll")));

            var badDirectory = Path.Combine(root, "bad", "v1");
            Directory.CreateDirectory(badDirectory);
            File.WriteAllText(Path.Combine(badDirectory, "app.json"), "{}");
            File.WriteAllText(Path.Combine(badDirectory, "BadApp.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                "  <PropertyGroup>\n" +
                "    <TargetFramework>net10.0</TargetFramework>\n" +
                "    <AssemblyName>BadApp</AssemblyName>\n" +
                "    <Nullable>enable</Nullable>\n" +
                "    <ImplicitUsings>enable</ImplicitUsings>\n" +
                "  </PropertyGroup>\n" +
                "</Project>\n");
            File.WriteAllText(Path.Combine(badDirectory, "Bad.cs"),
                "namespace GeneratedApp;\n\npublic sealed class Bad\n{\n    public string Missing => UnknownType.Value;\n}\n");

            var bad = await new DotNetAppBuilder().BuildAsync(badDirectory);
            Assert.False(bad.Success);
            Assert.Contains("dotnet build failed", bad.Detail);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Structural_Builder_Requires_The_Manifest()
    {
        var root = TempRoot();
        try
        {
            var versionDirectory = Path.Combine(root, "till", "v1");
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, "Something.cs"), "public sealed class Something\n{\n}\n");

            var result = await new StructuralAppBuilder().BuildAsync(versionDirectory);

            Assert.False(result.Success);
            Assert.Contains("app.json", result.Detail);
        }
        finally
        {
            DeleteRoot(root);
        }
    }
}
