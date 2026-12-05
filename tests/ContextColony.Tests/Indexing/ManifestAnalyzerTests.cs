using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;

namespace ContextColony.Tests.Indexing;

public class ManifestAnalyzerTests
{
    [Fact]
    public void PackageJson_dependencies_provided_package_and_frameworks()
    {
        const string json = """
            {
              "name": "@acme/storefront-web",
              "version": "1.2.0",
              "scripts": { "dev": "vite", "build": "tsc && vite build" },
              "dependencies": { "react": "^18.3.1", "axios": "^1.7.0" },
              "devDependencies": { "typescript": "^5.5.0", "vite": "^5.0.0" }
            }
            """;
        var r = AnalyzerTestKit.Analyze("package.json", json);
        var deps = r.Keys(GraphEdgeKind.DependsOn);
        Assert.Contains("package:npm:react", deps);
        Assert.Contains("package:npm:axios", deps);
        Assert.Contains("package:npm:typescript", deps);
        Assert.True(r.Facts.Single(f => f.TargetKey == "package:npm:typescript").Confidence < 0.9);
        Assert.Contains("npm:@acme/storefront-web", r.ProfileHints.ProvidesPackages);
        Assert.Contains("npm:react", r.ProfileHints.Packages);
        Assert.Contains("React", r.ProfileHints.Frameworks);
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.Configuration && s.Metadata!["configKind"] == "npm");
        Assert.Equal(5, r.Facts.Single(f => f.TargetKey == "package:npm:react").Line);
    }

    [Fact]
    public void Csproj_web_sdk_and_package_references()
    {
        const string xml = """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="MassTransit.RabbitMQ" Version="8.2.0" />
                <PackageReference Include="Acme.Contracts" Version="2.0.0" />
                <ProjectReference Include="..\Orders.Domain\Orders.Domain.csproj" />
              </ItemGroup>
            </Project>
            """;
        var r = AnalyzerTestKit.Analyze("src/Orders.Api/Orders.Api.csproj", xml);
        Assert.Contains("package:nuget:masstransit.rabbitmq", r.Keys(GraphEdgeKind.DependsOn));
        Assert.Contains("package:nuget:acme.contracts", r.Keys(GraphEdgeKind.DependsOn));
        Assert.Contains("ASP.NET Core", r.ProfileHints.Frameworks);
        Assert.Contains(".NET 10", r.ProfileHints.Frameworks);
        Assert.Contains("MassTransit", r.ProfileHints.Frameworks);
        Assert.Contains("nuget:Orders.Api", r.ProfileHints.ProvidesPackages);
        var config = r.Symbols.Single(s => s.Kind == SymbolKind.Configuration);
        Assert.Equal("Orders.Domain", config.Metadata!["projectReferences"]);
    }

    [Fact]
    public void Compose_appsettings_and_dockerfile()
    {
        const string compose = """
            services:
              orders-api:
                build: .
                ports: ["8080:8080"]
                environment:
                  ConnectionStrings__Orders: "Host=orders-db;Database=orders;Username=app;Password=[REDACTED:connection-string-password]"
                  Catalog__BaseUrl: http://catalog-service:8000
                depends_on: [orders-db, rabbitmq]
              orders-db:
                image: postgres:16
              rabbitmq:
                image: rabbitmq:3-management
              billing-worker:
                image: acme/billing-worker:latest
            """;
        var c = AnalyzerTestKit.Analyze("docker-compose.yml", compose);
        Assert.Contains(c.Facts, f => f.TargetKey == "db:orders" && f.TargetMetadata!["provider"] == "PostgreSQL");
        Assert.Contains(c.Facts, f => f.TargetKey == "service:catalog-service");
        Assert.Contains(c.Facts, f => f.TargetKey == "service:billing-worker" && f.Edge == GraphEdgeKind.DeploysWith);
        Assert.Contains(c.Facts, f => f.TargetKey == "infra:rabbitmq");
        Assert.Contains("PostgreSQL", c.ProfileHints.Databases);

        const string appsettings = """
            {
              // comments are allowed
              "ConnectionStrings": { "Default": "Server=sql.contoso.internal;Initial Catalog=Billing;User Id=sa;Password=[REDACTED:connection-string-password]" },
              "Stripe": { "BaseUrl": "https://api.stripe.com" },
              "Services": { "Orders": "http://orders-api/api/orders" },
            }
            """;
        var a = AnalyzerTestKit.Analyze("src/Billing/appsettings.json", appsettings);
        Assert.Contains(a.Facts, f => f.TargetKey == "db:billing" && f.TargetMetadata!["provider"] == "SQL Server");
        Assert.Contains("external:api.stripe.com", a.Keys(GraphEdgeKind.Calls));
        Assert.Contains("service:orders-api", a.Keys(GraphEdgeKind.Calls));
        Assert.Contains("endpoint:ANY /api/orders", a.Keys(GraphEdgeKind.Consumes));

        const string dockerfile = """
            FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
            WORKDIR /src
            FROM mcr.microsoft.com/dotnet/aspnet:10.0
            EXPOSE 8080
            ENTRYPOINT ["dotnet", "Orders.Api.dll"]
            """;
        var d = AnalyzerTestKit.Analyze("Dockerfile", dockerfile);
        var cfg = d.Symbols.Single();
        Assert.Equal("8080", cfg.Metadata!["exposedPorts"]);
        Assert.Equal("mcr.microsoft.com/dotnet/aspnet:10.0", cfg.Metadata["runtimeImage"]);
        Assert.Contains(d.ProfileHints.EntryPoints, e => e.Contains("ENTRYPOINT"));
    }

    [Fact]
    public void OpenApi_yaml_paths_become_endpoints()
    {
        const string yaml = """
            openapi: 3.0.1
            info:
              title: Catalog API
              version: "1.0"
            paths:
              /api/catalog/products:
                get:
                  operationId: listProducts
                  responses:
                    '200':
                      content:
                        application/json:
                          schema:
                            type: array
                            items:
                              $ref: '#/components/schemas/Product'
              /api/catalog/products/{id}:
                put:
                  operationId: updateProduct
                  requestBody:
                    content:
                      application/json:
                        schema:
                          $ref: '#/components/schemas/ProductUpdate'
            components:
              schemas:
                Product:
                  type: object
                  properties:
                    id: { type: integer }
                    name: { type: string }
            """;
        var r = AnalyzerTestKit.Analyze("docs/openapi.yaml", yaml);
        Assert.Contains("endpoint:GET /api/catalog/products", r.Keys(GraphEdgeKind.Exposes));
        Assert.Contains("endpoint:PUT /api/catalog/products/{}", r.Keys(GraphEdgeKind.Exposes));
        var put = r.Endpoints().Single(e => e.Metadata!["method"] == "PUT");
        Assert.Equal("ProductUpdate", put.Metadata!["requestTypes"]);
        Assert.Equal("Product[]", r.Endpoints().Single(e => e.Metadata!["method"] == "GET").Metadata!["responseTypes"]);
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.MessageContract && s.Name == "Product" && s.Metadata!["properties"].Contains("name:string"));
    }

    [Fact]
    public void Markdown_readme_and_adr()
    {
        const string readme = """
            # Orders API

            [![build](https://img.shields.io/badge.svg)](https://example.com)

            The Orders API owns the order lifecycle for the Acme storefront. It accepts orders and publishes order events.

            ## Running
            dotnet run
            """;
        var r = AnalyzerTestKit.Analyze("README.md", readme);
        Assert.StartsWith("The Orders API owns the order lifecycle", r.ProfileHints.Summary);
        Assert.Equal("The Orders API owns the order lifecycle for the Acme storefront.", r.ProfileHints.Purpose);

        const string adr = """
            # 3. Use RabbitMQ for integration events

            Date: 2025-04-01

            ## Status
            Accepted

            ## Context
            Services need asynchronous communication.

            ## Decision
            We publish integration events on RabbitMQ via MassTransit.

            ## Consequences
            Consumers must be idempotent.
            """;
        var a = AnalyzerTestKit.Analyze("docs/adr/0003-use-rabbitmq.md", adr);
        var section = a.Symbols.Single();
        Assert.Equal(SymbolKind.Section, section.Kind);
        Assert.Equal("true", section.Metadata!["adr"]);
        Assert.Equal("Accepted", section.Metadata["status"]);
        Assert.Equal("0003", section.Metadata["number"]);
        Assert.Contains("RabbitMQ", section.Metadata["decision"]);
    }

    [Fact]
    public void Generic_fallback_chunks_unknown_code()
    {
        var lines = string.Join("\n", Enumerable.Range(1, 400).Select(i => i % 40 == 0 ? "" : $"echo line {i}"));
        var r = AnalyzerTestKit.Analyze("scripts/deploy.sh", lines);
        Assert.True(r.Symbols.Count >= 3);
        Assert.All(r.Symbols, s => Assert.Equal(SymbolKind.Module, s.Kind));
        Assert.Equal(1, r.Symbols[0].StartLine);
        Assert.Equal(400, r.Symbols[^1].EndLine);
    }
}
