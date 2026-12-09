using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Core.Http;
using Odin.Services.Configuration;
using Odin.Services.Email.Dkim;
using Odin.Services.Email.Mailbox;

namespace Odin.Services.Tests.Email.Mailbox;

// Wire-shape tests over a scripted HTTP stub - the CI-runnable half of the
// provider's coverage (the docker-gated StalwartMailboxProviderTests exercise the
// same calls against a real Stalwart). Payload shapes per
// docs/stalwart-admin-api-notes.md.
public class StalwartMailboxProviderWireTests
{
    private const string Domain = "frodo.example.test";

    private readonly List<(string url, JsonNode? body)> _requests = [];
    private readonly Queue<string> _responses = new();

    private StalwartMailboxProvider CreateProvider()
    {
        _requests.Clear();
        _responses.Clear();

        var handler = new ScriptedHandler(request =>
        {
            var body = request.Content == null ? null : JsonNode.Parse(request.Content.ReadAsStringAsync().Result);
            _requests.Add((request.RequestUri!.PathAndQuery, body));

            if (request.RequestUri!.PathAndQuery == "/jmap/session")
            {
                return """{"primaryAccounts":{"urn:stalwart:jmap":"dadmin"}}""";
            }
            return _responses.Count > 0 ? _responses.Dequeue() : """{"methodResponses":[["error",{"type":"unscripted"},"0"]]}""";
        });

        var httpClientFactory = new Mock<IDynamicHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient(It.IsAny<string>(), It.IsAny<Action<ClientHandlerConfig>?>()))
            .Returns(() => new HttpClient(handler));

        return new StalwartMailboxProvider(
            new Mock<ILogger<StalwartMailboxProvider>>().Object,
            httpClientFactory.Object,
            new OdinConfiguration
            {
                Email = new OdinConfiguration.EmailSection
                {
                    Stalwart = new OdinConfiguration.StalwartSection
                    {
                        BaseUrl = "http://stalwart.test",
                        AdminUsername = "admin",
                        AdminPassword = "secret",
                    },
                },
            });
    }

    private static string GetResponse(string method, string listJson) =>
        """{"methodResponses":[["METHOD",{"accountId":"dadmin","list":LIST,"notFound":[]},"0"]]}"""
            .Replace("METHOD", method).Replace("LIST", listJson);

    private static string SetResponse(string method, string createdId = "newid") =>
        """{"methodResponses":[["METHOD",{"accountId":"dadmin","created":{"c1":{"id":"ID"}}},"0"]]}"""
            .Replace("METHOD", method).Replace("ID", createdId);

    private static string UpdatedResponse(string method, string updatedId) =>
        """{"methodResponses":[["METHOD",{"accountId":"dadmin","updated":{"ID":null}},"0"]]}"""
            .Replace("METHOD", method).Replace("ID", updatedId);

    private JsonNode? MethodArgs(int requestIndex) => _requests[requestIndex].body?["methodCalls"]?[0]?[1];
    private string MethodName(int requestIndex) => _requests[requestIndex].body?["methodCalls"]?[0]?[0]?.GetValue<string>() ?? "";

    //

    [Test]
    public async Task CreateMailboxIsIdempotent_ExistingAccountMeansNoCreateCall()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));

        await provider.CreateMailboxAsync(Domain, $"frodo@{Domain}");

        Assert.That(_requests.Select(r => r.url).Count(u => u == "/jmap"), Is.EqualTo(2), "two lookups, zero writes");
    }

    [Test]
    public async Task CreateMailboxCreatesUserVariantWithServerSetFieldsOmitted()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", "[]"));
        _responses.Enqueue(SetResponse("x:Domain/set", "d1"));
        _responses.Enqueue(GetResponse("x:Account/get", "[]"));
        _responses.Enqueue(SetResponse("x:Account/set", "a1"));

        await provider.CreateMailboxAsync(Domain, $"frodo@{Domain}");

        var accountCreate = MethodArgs(4)?["create"]?["c1"]!;
        Assert.That(MethodName(4), Is.EqualTo("x:Account/set"));
        Assert.That(accountCreate["@type"]!.GetValue<string>(), Is.EqualTo("User"));
        Assert.That(accountCreate["name"]!.GetValue<string>(), Is.EqualTo("frodo"));
        Assert.That(accountCreate["domainId"]!.GetValue<string>(), Is.EqualTo("d1"));
        Assert.That(accountCreate["emailAddress"], Is.Null, "serverSet - derived from name@domain");
    }

    [Test]
    public async Task AliasesSerializeAsNumericKeyedMap()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));
        _responses.Enqueue(UpdatedResponse("x:Account/set", "a1"));

        await provider.SetAliasesAsync(Domain, ["mail", "hello"]);

        var aliases = (JsonObject)MethodArgs(4)!["update"]!["a1"]!["aliases"]!;
        Assert.That(aliases.Select(kv => kv.Key), Is.EqualTo(new[] { "0", "1" }), "registry List<T> = numeric string keys");
        Assert.That(aliases["0"]!["name"]!.GetValue<string>(), Is.EqualTo("mail"));
        Assert.That(aliases["0"]!["domainId"]!.GetValue<string>(), Is.EqualTo("d1"));
        Assert.That(aliases["0"]!["enabled"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public async Task EncryptionAtRestEncryptsOnAppendToTheUploadedKey()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));
        _responses.Enqueue(GetResponse("x:PublicKey/get", "[]"));
        _responses.Enqueue(SetResponse("x:PublicKey/set", "k1"));
        _responses.Enqueue(UpdatedResponse("x:Account/set", "a1"));
        _responses.Enqueue(GetResponse("x:PublicKey/get", """[{"id":"k1","key":"CERT"}]"""));

        await provider.SetEncryptionKeyAsync(Domain, "CERT");

        Assert.That(MethodName(5), Is.EqualTo("x:Account/set"));
        var encryption = MethodArgs(5)!["update"]!["a1"]!["encryptionAtRest"]!;
        Assert.That(encryption["@type"]!.GetValue<string>(), Is.EqualTo("Aes256"));
        Assert.That(encryption["publicKey"]!.GetValue<string>(), Is.EqualTo("k1"));
        Assert.That(encryption["encryptOnAppend"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public async Task DisablingEncryptionAtRestSetsTheDisabledVariant()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));
        _responses.Enqueue(UpdatedResponse("x:Account/set", "a1"));

        await provider.DisableEncryptionAtRestAsync(Domain);

        Assert.That(MethodName(3), Is.EqualTo("x:Account/set"));
        var encryption = (JsonObject)MethodArgs(3)!["update"]!["a1"]!["encryptionAtRest"]!;
        Assert.That(encryption.Select(kv => kv.Key), Is.EqualTo(new[] { "@type" }));
        Assert.That(encryption["@type"]!.GetValue<string>(), Is.EqualTo("Disabled"));
    }

    [Test]
    public async Task DkimPrivateKeyTravelsAsSecretTextVariantInPem()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:DkimSignature/get", "[]"));
        _responses.Enqueue(SetResponse("x:DkimSignature/set", "k1"));

        var key = DkimKeyGenerator.GenerateEd25519Key("s1");
        await provider.SetDkimKeyAsync(Domain, key);

        var create = MethodArgs(3)?["create"]?["c1"]!;
        Assert.That(create["@type"]!.GetValue<string>(), Is.EqualTo("Dkim1Ed25519Sha256"));
        Assert.That(create["selector"]!.GetValue<string>(), Is.EqualTo("s1"));
        Assert.That(create["privateKey"]!["@type"]!.GetValue<string>(), Is.EqualTo("Text"));
        Assert.That(create["privateKey"]!["secret"]!.GetValue<string>(), Does.StartWith("-----BEGIN PRIVATE KEY-----"));
    }

    [Test]
    public async Task AppPasswordReturnsTheServerGeneratedSecret()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));
        _responses.Enqueue("""{"methodResponses":[["x:AppPassword/set",{"accountId":"a1","created":{"c1":{"id":"p1","secret":"app_generated"}}},"0"]]}""");

        var provision = await provider.ProvisionAppPasswordAsync(Domain, $"frodo@{Domain}", "Thunderbird");

        Assert.That(provision.Secret, Is.EqualTo("app_generated"));
        Assert.That(provision.Id, Is.EqualTo("p1"));
        Assert.That(MethodArgs(3)?["accountId"]!.GetValue<string>(), Is.EqualTo("a1"), "child objects use the USER's account context");
    }

    /// <summary>
    /// The live server answers a destroy of an unknown id with notDestroyed/notFound rather than
    /// failing the request. Revoke is contractually idempotent, so that one reason is success.
    /// </summary>
    [Test]
    public async Task RevokingAnAlreadyGoneAppPasswordSucceeds()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));
        _responses.Enqueue("""{"methodResponses":[["x:AppPassword/set",{"accountId":"a1","notDestroyed":{"p1":{"type":"notFound"}}},"0"]]}""");

        Assert.DoesNotThrowAsync(() => provider.RevokeAppPasswordAsync(Domain, "p1"));
        await Task.CompletedTask;
    }

    /// <summary>Any other destroy failure is a real failure and must not be swallowed.</summary>
    [Test]
    public void RevokingWithAnUnexpectedFailureThrows()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1"}]"""));
        _responses.Enqueue("""{"methodResponses":[["x:AppPassword/set",{"accountId":"a1","notDestroyed":{"p1":{"type":"forbidden"}}},"0"]]}""");

        Assert.ThrowsAsync<OdinSystemException>(() => provider.RevokeAppPasswordAsync(Domain, "p1"));
    }

    [Test]
    public async Task MailboxStatusReadsQuotaAndCounts()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get",
            """[{"id":"a1","name":"frodo","domainId":"d1","@type":"User","usedDiskQuota":4096,"quotas":{"maxDiskQuota":10485760}}]"""));
        // Mailboxes are matched on role, not on their (localised) display names.
        _responses.Enqueue("""{"methodResponses":[["Mailbox/get",{"accountId":"a1","list":[{"id":"m1","name":"Inbox","role":"inbox","totalEmails":7,"unreadEmails":3},{"id":"m2","name":"Junk Mail","role":"junk","totalEmails":2,"unreadEmails":2}]},"0"]]}""");
        // The queue is the whole mail server's: asked for this identity's sender, which Stalwart matches anywhere in
        // the address, and then only what this identity sent counts
        _responses.Enqueue("""{"methodResponses":[["x:QueuedMessage/query",{"ids":["q1","q2","q3","q4","q5"]},"0"]]}""");
        _responses.Enqueue(GetResponse("x:QueuedMessage/get", """
            [{"id":"q1","returnPath":"frodo@frodo.example.test"},{"id":"q2","returnPath":"Frodo@frodo.example.test"},
             {"id":"q3","returnPath":"frodo@frodo.example.test.other"},{"id":"q4","returnPath":{"odd":true}},{"id":"q5"}]
            """));

        var status = await provider.GetMailboxStatusAsync(Domain);

        Assert.That(status, Is.Not.Null);
        Assert.That(status!.UsedBytes, Is.EqualTo(4096));
        Assert.That(status.QuotaBytes, Is.EqualTo(10485760));
        Assert.That(status.InboxTotal, Is.EqualTo(7));
        Assert.That(status.InboxUnread, Is.EqualTo(3));
        Assert.That(status.JunkTotal, Is.EqualTo(2));
        Assert.That(status.QueuedOutbound, Is.EqualTo(2), "only this identity's own outbound mail");

        var query = MethodArgs(_requests.Count - 2);
        Assert.That(MethodName(_requests.Count - 2), Is.EqualTo("x:QueuedMessage/query"));
        Assert.That(query?["filter"]?["returnPath"]?.GetValue<string>(), Is.EqualTo("@frodo.example.test"));
        var get = MethodArgs(_requests.Count - 1);
        Assert.That(get?["ids"]?.ToJsonString(), Is.EqualTo("""["q1","q2","q3","q4","q5"]"""),
            "only the messages the sender filter found are read");
        Assert.That(get?["properties"]?.ToJsonString(), Is.EqualTo("""["returnPath"]"""), "and only their sender");
    }

    /// <summary>Every message the sender filter finds is read, in batches one get accepts.</summary>
    [Test]
    public async Task MailboxStatusReadsALargeQueueInBatches()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get", """[{"id":"a1","name":"frodo","domainId":"d1","@type":"User"}]"""));
        _responses.Enqueue("""{"methodResponses":[["Mailbox/get",{"accountId":"a1","list":[]},"0"]]}""");
        var ids = Enumerable.Range(1, 150).Select(i => $"q{i}").ToList();
        _responses.Enqueue($$"""{"methodResponses":[["x:QueuedMessage/query",{"ids":{{new JsonArray(ids.Select(id => (JsonNode?)id).ToArray()).ToJsonString()}}},"0"]]}""");
        string Batch(IEnumerable<string> batch) => GetResponse("x:QueuedMessage/get",
            new JsonArray(batch.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["returnPath"] = "frodo@frodo.example.test" }).ToArray()).ToJsonString());
        _responses.Enqueue(Batch(ids.Take(100)));
        _responses.Enqueue(Batch(ids.Skip(100)));

        var status = await provider.GetMailboxStatusAsync(Domain);

        Assert.That(status!.QueuedOutbound, Is.EqualTo(150));
        Assert.That(MethodArgs(_requests.Count - 2)?["ids"]?.AsArray().Count, Is.EqualTo(100));
        Assert.That(MethodArgs(_requests.Count - 1)?["ids"]?.AsArray().Count, Is.EqualTo(50));
    }

    /// <summary>A queue Stalwart can't report leaves the rest of the status as it is.</summary>
    [Test]
    public async Task MailboxStatusKeepsTheRestWhenTheQueueCanNotBeRead()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get",
            """[{"id":"a1","name":"frodo","domainId":"d1","@type":"User","usedDiskQuota":4096,"quotas":{}}]"""));
        _responses.Enqueue("""{"methodResponses":[["Mailbox/get",{"accountId":"a1","list":[]},"0"]]}""");
        _responses.Enqueue("""{"methodResponses":[["error",{"type":"requestTooLarge"},"0"]]}""");

        var status = await provider.GetMailboxStatusAsync(Domain);

        Assert.That(status, Is.Not.Null, "the queue is one line of the status");
        Assert.That(status!.UsedBytes, Is.EqualTo(4096));
        Assert.That(status.QueuedOutbound, Is.Zero);
    }

    /// <summary>An unreported quota is unlimited, not an error.</summary>
    [Test]
    public async Task MailboxStatusWithoutAQuotaReportsNullQuota()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", """[{"id":"d1","name":"frodo.example.test"}]"""));
        _responses.Enqueue(GetResponse("x:Account/get",
            """[{"id":"a1","name":"frodo","domainId":"d1","@type":"User","usedDiskQuota":0,"quotas":{}}]"""));
        _responses.Enqueue("""{"methodResponses":[["Mailbox/get",{"accountId":"a1","list":[]},"0"]]}""");
        // Nothing from this identity in the queue: no messages to read
        _responses.Enqueue("""{"methodResponses":[["x:QueuedMessage/query",{"ids":[]},"0"]]}""");

        var status = await provider.GetMailboxStatusAsync(Domain);

        Assert.That(status!.QuotaBytes, Is.Null);
        Assert.That(status.InboxUnread, Is.Zero, "no mailboxes reported is zero, not a failure");
        Assert.That(status.QueuedOutbound, Is.Zero);
        Assert.That(MethodName(_requests.Count - 1), Is.EqualTo("x:QueuedMessage/query"), "nothing found, nothing read");
    }

    /// <summary>A mail server that cannot answer must not take the status screen down.</summary>
    [Test]
    public async Task MailboxStatusDegradesWhenTheDomainIsUnknown()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", "[]"));

        Assert.That(await provider.GetMailboxStatusAsync(Domain), Is.Null);
    }

    [Test]
    public void FailedSetsThrowWithTheServersDiagnostics()
    {
        var provider = CreateProvider();
        _responses.Enqueue(GetResponse("x:Domain/get", "[]"));
        _responses.Enqueue(
            """{"methodResponses":[["x:Domain/set",{"accountId":"dadmin","notCreated":{"c1":{"type":"invalidProperties","description":"boom"}}},"0"]]}""");

        var exception = Assert.ThrowsAsync<OdinSystemException>(() => provider.CreateMailboxAsync(Domain, $"frodo@{Domain}"));
        Assert.That(exception!.Message, Does.Contain("notCreated").And.Contain("boom"));
    }

    //

    private class ScriptedHandler(Func<HttpRequestMessage, string> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responder(request)),
            });
        }
    }
}
