using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Management controllers that are not there. Each stands at an address, takes one user
/// name and password, shows one certificate, and has machines that are on or off. It
/// answers the way the Redfish standard describes, and writes down every order it was sent.
/// So the tests that use it show what EntKube asks and decides; that a real controller
/// answers like this one is not shown here.
/// </summary>
public sealed class PretendControllers
{
    public sealed class Machine
    {
        public string PowerState { get; set; } = "Off";

        public string? Uuid { get; set; }

        public string? Serial { get; set; }

        /// <summary>The orders it says it takes. Empty when it does not say.</summary>
        public List<string> Takes { get; set; } = ["On", "ForceOff", "GracefulShutdown", "ForceRestart"];

        /// <summary>Where it says orders go. Nothing when it does not say.</summary>
        public string? OrdersGoTo { get; set; }
    }

    public sealed class Controller
    {
        public string User { get; set; } = "admin";

        public string Password { get; set; } = "calvin";

        public string Shows { get; set; } = new string('a', 64);

        public Dictionary<string, Machine> Machines { get; } = [];

        /// <summary>Why nothing comes back, when nothing does.</summary>
        public string? DoesNotAnswer { get; set; }

        /// <summary>The status every order is turned away with, when they are.</summary>
        public int? TurnsOrdersAwayWith { get; set; }

        public Machine TheMachine => Machines.Values.Single();
    }

    private readonly Dictionary<string, Controller> at = [];

    /// <summary>Every order a controller was sent: where it stands, the path, and the order's word.</summary>
    public List<(string Endpoint, string Path, string Order)> Orders { get; } = [];

    /// <summary>Every question and order, with the user name and password it came with.</summary>
    public List<(string Endpoint, string Method, string Path, string User, string Password)> Heard { get; } = [];

    public Controller At(string endpoint) => at[endpoint];

    /// <summary>A controller on a server's own board: one machine.</summary>
    public Controller Stand(string endpoint, string? uuid, string powerState = "Off", string systemPath = "/redfish/v1/Systems/1")
    {
        Controller controller = new Controller();
        controller.Machines[systemPath] = new Machine { PowerState = powerState, Uuid = uuid, Serial = "SN-" + endpoint[^2..] };
        at[endpoint] = controller;
        return controller;
    }

    public Task<RedfishAnswer> SendAsync(RedfishRequest request, CancellationToken ct)
    {
        Heard.Add((request.To.Endpoint, request.Method.Method, request.Path, request.To.User, request.To.Password));

        if (!at.TryGetValue(request.To.Endpoint, out Controller? controller) || controller.DoesNotAnswer is not null)
        {
            return Task.FromResult(new RedfishAnswer(0, "", null, $"The controller did not answer: {controller?.DoesNotAnswer ?? "No route to host"}"));
        }

        // The real way out refuses to speak to another certificate than the one written down.

        if (request.To.PinnedFingerprint is not null && request.To.PinnedFingerprint != controller.Shows)
        {
            return Task.FromResult(new RedfishAnswer(0, "", controller.Shows, "What answers at the controller's address shows another certificate than the one it showed when it was added."));
        }

        if (request.To.User != controller.User || request.To.Password != controller.Password)
        {
            return Task.FromResult(new RedfishAnswer(401, "{}", controller.Shows));
        }

        if (request.Method == HttpMethod.Get && request.Path == "/redfish/v1/Systems")
        {
            object list = new { Members = controller.Machines.Keys.Select(path => new Dictionary<string, string> { ["@odata.id"] = path }) };
            return Task.FromResult(new RedfishAnswer(200, JsonSerializer.Serialize(list), controller.Shows));
        }

        if (request.Method == HttpMethod.Get && controller.Machines.TryGetValue(request.Path, out Machine? machine))
        {
            Dictionary<string, object?> reset = new Dictionary<string, object?> { ["target"] = machine.OrdersGoTo ?? request.Path + "/Actions/ComputerSystem.Reset" };

            if (machine.Takes.Count > 0)
            {
                reset["ResetType@Redfish.AllowableValues"] = machine.Takes;
            }

            Dictionary<string, object?> page = new Dictionary<string, object?>
            {
                ["PowerState"] = machine.PowerState,
                ["UUID"] = machine.Uuid,
                ["SerialNumber"] = machine.Serial,
                ["Actions"] = new Dictionary<string, object?> { ["#ComputerSystem.Reset"] = reset },
            };

            return Task.FromResult(new RedfishAnswer(200, JsonSerializer.Serialize(page), controller.Shows));
        }

        KeyValuePair<string, Machine> ordered = controller.Machines
            .FirstOrDefault(m => (m.Value.OrdersGoTo ?? m.Key + "/Actions/ComputerSystem.Reset") == request.Path);

        if (request.Method == HttpMethod.Post && ordered.Value is not null)
        {
            string order = JsonDocument.Parse(request.Body!).RootElement.GetProperty("ResetType").GetString()!;
            Orders.Add((request.To.Endpoint, request.Path, order));

            if (controller.TurnsOrdersAwayWith is not null)
            {
                return Task.FromResult(new RedfishAnswer(controller.TurnsOrdersAwayWith.Value, "{\"error\":\"busy\"}", controller.Shows));
            }

            ordered.Value.PowerState = order is "On" or "ForceOn" ? "On" : "Off";
            return Task.FromResult(new RedfishAnswer(204, "", controller.Shows));
        }

        return Task.FromResult(new RedfishAnswer(404, "{\"error\":\"no such thing\"}", controller.Shows));
    }
}

/// <summary>The small decisions about what a management controller said.</summary>
public class RedfishRulesTests
{
    [Theory]
    [InlineData("https://10.0.9.41", null)]
    [InlineData(" https://BMC-7.rack.example:8443/ ", null)]
    [InlineData("", "Give the controller's address, such as https://10.0.9.41.")]
    [InlineData("10.0.9.41", "Give the controller's address, such as https://10.0.9.41.")]
    [InlineData("http://10.0.9.41", "The controller's address must begin with https://. A password is sent with every question.")]
    [InlineData("https://admin:calvin@10.0.9.41", "Give the controller's address only, such as https://10.0.9.41, without a user name, a path or a question after it.")]
    [InlineData("https://10.0.9.41/redfish/v1", "Give the controller's address only, such as https://10.0.9.41, without a user name, a path or a question after it.")]
    [InlineData("https://10.0.9.41/?x=1", "Give the controller's address only, such as https://10.0.9.41, without a user name, a path or a question after it.")]
    public void AnAddress_IsTaken_OnlyWhenItIsOneSpokenToOverTls_AndNothingMore(string endpoint, string? why)
    {
        // Act
        string? reason = RedfishRules.WhyNotAnEndpoint(endpoint);

        // Assert
        reason.Should().Be(why);
    }

    [Fact]
    public void AnAddress_IsKeptInOneSpelling_SoTheSameControllerIsNotAddedTwice()
    {
        // Act
        string kept = RedfishRules.Tidy(" https://BMC-7.Rack.example:8443/ ");

        // Assert
        kept.Should().Be("https://bmc-7.rack.example:8443");
    }

    [Theory]
    [InlineData("/redfish/v1/Systems/1", true)]
    [InlineData("/redfish/v1/Systems/System.Embedded.1/Actions/ComputerSystem.Reset", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("redfish/v1/Systems/1", false)]
    [InlineData("//elsewhere.example/redfish", false)]
    [InlineData("https://elsewhere.example/redfish", false)]
    [InlineData("/redfish/../../etc", false)]
    [InlineData("/redfish/v1?to=elsewhere", false)]
    [InlineData("/redfish/v1#x", false)]
    [InlineData("/redfish\\v1", false)]
    [InlineData("/redfish/v1/Systems/ 1", false)]
    [InlineData("/redfish/v1/Systems/ö", false)]
    public void WhereAControllerPointsNext_IsFollowed_OnlyWhenItIsAPlainPathOnTheControllerItself(string? path, bool followed)
    {
        // Act
        bool isOne = RedfishRules.IsAPathOnTheController(path);

        // Assert
        isOne.Should().Be(followed);
    }

    [Fact]
    public void APathLongerThanAnyControllerHas_IsNotFollowed()
    {
        // Act
        bool atTheLimit = RedfishRules.IsAPathOnTheController("/" + new string('a', 299));
        bool beyond = RedfishRules.IsAPathOnTheController("/" + new string('a', 300));

        // Assert
        atTheLimit.Should().BeTrue();
        beyond.Should().BeFalse();
    }

    [Theory]
    [InlineData("On", BareMetalPowerState.On)]
    [InlineData("Off", BareMetalPowerState.Off)]
    [InlineData("PoweringOn", BareMetalPowerState.Changing)]
    [InlineData("PoweringOff", BareMetalPowerState.Changing)]
    [InlineData("Paused", BareMetalPowerState.Changing)]
    [InlineData("on", BareMetalPowerState.Unknown)]
    [InlineData("Hibernating", BareMetalPowerState.Unknown)]
    [InlineData(null, BareMetalPowerState.Unknown)]
    public void TheControllersWordForThePower_IsReadAsOnOffOrOnItsWay_AndAWordWeDoNotKnowAsUnknown(string? said, BareMetalPowerState means)
    {
        // Act
        BareMetalPowerState state = RedfishRules.StateOf(said);

        // Assert
        state.Should().Be(means);
    }

    [Theory]
    [InlineData(true, new string[] { "On", "ForceOff" }, "On")]
    [InlineData(true, new string[] { "ForceOn", "ForceOff" }, "ForceOn")]
    [InlineData(true, new string[] { "ForceOff", "ForceRestart" }, null)]
    [InlineData(false, new string[] { "On", "ForceOff", "GracefulShutdown" }, "ForceOff")]
    [InlineData(false, new string[] { "On", "GracefulShutdown" }, "GracefulShutdown")]
    [InlineData(false, new string[] { "On", "ForceRestart" }, null)]
    [InlineData(true, new string[0], "On")]
    [InlineData(false, new string[0], "ForceOff")]
    public void TheOrder_IsOneTheControllerSaysItTakes_AndTheUsualOneWhenItDoesNotSay(bool on, string[] taken, string? order)
    {
        // Act
        string? chosen = RedfishRules.OrderFor(on, taken);

        // Assert
        chosen.Should().Be(order);
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555550041", "11111111-2222-3333-4444-555555550041", true)]
    [InlineData("11111111-2222-3333-4444-555555550041", "11111111-2222-3333-4444-555555550042", false)]
    [InlineData("AABBCCDD-EEFF-0011-2233-445566778899", "aabbccdd-eeff-0011-2233-445566778899", true)]
    [InlineData("aabbccdd-eeff-0011-2233-445566778899", "ddccbbaa-ffee-1100-2233-445566778899", true)]
    [InlineData("ddccbbaa-ffee-1100-2233-445566778899", "aabbccdd-eeff-0011-2233-445566778899", true)]
    [InlineData("aabbccdd-eeff-0011-2233-445566778899", "ddccbbaa-ffee-1100-3322-445566778899", false)]
    [InlineData("00000000-0000-0000-0000-000000000000", "00000000-0000-0000-0000-000000000000", false)]
    [InlineData(null, null, false)]
    [InlineData("not a uuid", "not a uuid", false)]
    [InlineData("11111111-2222-3333-4444-555555550041", null, false)]
    public void AMachineIsRecognised_ByItsUuid_AlsoWhenOneOfTheTwoWritesTheFirstThreeGroupsBackwards(string? controllerSays, string? machineSays, bool same)
    {
        // Act
        bool recognised = RedfishRules.IsTheSameMachine(controllerSays, machineSays);

        // Assert
        recognised.Should().Be(same);
    }

    [Fact]
    public void WhatAControllerSaysAboutItsMachine_IsKeptWithoutControlCharacters_AndCutToSize()
    {
        // Act
        string? tidy = RedfishRules.Kept("  SN\u0007-12\n34 ");
        string? cut = RedfishRules.Kept(new string('x', 70));
        string? nothing = RedfishRules.Kept(" \t ");

        // Assert
        tidy.Should().Be("SN-1234");
        cut.Should().Be(new string('x', 64));
        nothing.Should().BeNull();
    }

    [Fact]
    public void WhatAControllerAnswered_IsShownWithoutControlCharacters_AndOnlyItsStart()
    {
        // Act
        string shown = RedfishRules.WhatItSaid("\u001b[31m" + new string('e', 400));
        string empty = RedfishRules.WhatItSaid(" \n ");

        // Assert
        shown.Should().Be("[31m" + new string('e', 296) + "…");
        empty.Should().Be("(nothing)");
    }
}

/// <summary>What EntKube asks a management controller, and how it reads the answers.</summary>
public class RedfishClientTests
{
    private const string Endpoint = "https://10.0.9.41";

    private readonly PretendControllers controllers = new();

    private static PowerSwitchAddress Address(string? systemPath = null, string password = "calvin") =>
        new PowerSwitchAddress(Endpoint, systemPath, "admin", password, PinnedFingerprint: null);

    private RedfishClient Client() => new RedfishClient(controllers.SendAsync);

    [Fact]
    public async Task Reading_FindsTheOneMachineOfAController_AndSaysHowItIsAndHowItIsSwitched()
    {
        // Arrange
        controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041", "On", "/redfish/v1/Systems/System.Embedded.1");

        // Act
        PowerAnswer answer = await Client().ReadAsync(Address());

        // Assert
        answer.Problem.Should().BeNull();
        answer.Reading.Should().BeEquivalentTo(new PowerReading(
            BareMetalPowerState.On,
            "/redfish/v1/Systems/System.Embedded.1",
            "11111111-2222-3333-4444-555555550041",
            "SN-41",
            "/redfish/v1/Systems/System.Embedded.1/Actions/ComputerSystem.Reset",
            ["On", "ForceOff", "GracefulShutdown", "ForceRestart"],
            new string('a', 64)));
    }

    [Fact]
    public async Task Reading_AControllerOfSeveralMachines_AsksWhichOne_AndReadsTheOneThatIsNamed()
    {
        // Arrange: a chassis controller with two blades.
        PretendControllers.Controller chassis = controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041", "Off", "/redfish/v1/Systems/Blade1");
        chassis.Machines["/redfish/v1/Systems/Blade2"] = new PretendControllers.Machine { PowerState = "On", Uuid = "11111111-2222-3333-4444-555555550042" };

        // Act
        PowerAnswer unsaid = await Client().ReadAsync(Address());
        PowerAnswer said = await Client().ReadAsync(Address("/redfish/v1/Systems/Blade2"));

        // Assert
        unsaid.Reading.Should().BeNull();
        unsaid.Problem.Should().Be("The controller looks after 2 machines (/redfish/v1/Systems/Blade1, /redfish/v1/Systems/Blade2). Say which one this is.");
        said.Reading!.Uuid.Should().Be("11111111-2222-3333-4444-555555550042");
        said.Reading.State.Should().Be(BareMetalPowerState.On);
    }

    [Fact]
    public async Task Reading_SaysWhy_WhenThePasswordIsNotTaken_NothingAnswers_OrWhatAnswersIsNoController()
    {
        // Arrange
        controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041");

        // Act
        PowerAnswer wrongPassword = await Client().ReadAsync(Address(password: "guess"));
        PowerAnswer noSuchMachine = await Client().ReadAsync(Address("/redfish/v1/Systems/7"));

        controllers.At(Endpoint).DoesNotAnswer = "Connection refused";
        PowerAnswer silent = await Client().ReadAsync(Address());

        PowerAnswer aWebPage = await new RedfishClient((_, _) => Task.FromResult(new RedfishAnswer(200, "<html>Welcome</html>", "ff"))).ReadAsync(Address());
        PowerAnswer aList = await new RedfishClient((_, _) => Task.FromResult(new RedfishAnswer(200, "[1,2]", "ff"))).ReadAsync(Address());

        // Assert
        wrongPassword.Problem.Should().Be("The controller did not accept the user name and password.");
        noSuchMachine.Problem.Should().Be("The controller answered 404 when asked for /redfish/v1/Systems/7: {\"error\":\"no such thing\"}");
        silent.Problem.Should().Be("The controller did not answer: Connection refused");
        aWebPage.Problem.Should().Be("What answered at /redfish/v1/Systems is not a management controller that speaks Redfish.");
        aList.Problem.Should().Be("What answered at /redfish/v1/Systems is not a management controller that speaks Redfish.");
    }

    [Fact]
    public async Task Reading_AControllerWithNoMachine_SaysSo()
    {
        // Arrange
        controllers.Stand(Endpoint, null).Machines.Clear();

        // Act
        PowerAnswer answer = await Client().ReadAsync(Address());

        // Assert
        answer.Problem.Should().Be("The controller answered and named no machine.");
    }

    [Theory]
    [InlineData("https://elsewhere.example/redfish/v1/Systems/1")]
    [InlineData("//elsewhere.example/Systems/1")]
    [InlineData("/redfish/v1/Systems/1?next=elsewhere")]
    public async Task AControllerThatNamesAMachineSomewhereElse_IsNotFollowedThere(string pointsTo)
    {
        // Arrange: the list of machines points off the controller.
        controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041", "Off", pointsTo);

        // Act
        PowerAnswer answer = await Client().ReadAsync(Address());

        // Assert: said so, and the password went nowhere but to the list.
        answer.Problem.Should().Be($"\"{pointsTo}\" is not a place on the controller.");
        controllers.Heard.Select(h => h.Path).Should().Equal("/redfish/v1/Systems");
    }

    [Theory]
    [InlineData("https://elsewhere.example/reset")]
    [InlineData("//elsewhere.example/reset")]
    [InlineData("/redfish/v1/../../reset")]
    public async Task AControllerThatSendsOrdersSomewhereElse_IsNotOneThatCanBeSwitched(string ordersGoTo)
    {
        // Arrange
        controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041").TheMachine.OrdersGoTo = ordersGoTo;

        // Act
        PowerAnswer answer = await Client().ReadAsync(Address());

        // Assert
        answer.Reading.Should().BeNull();
        answer.Problem.Should().Be("The controller answered, and did not say how its machine is switched on and off.");
    }

    [Fact]
    public async Task Switching_SendsTheOrderToWhereTheControllerSaid_OnAndOff()
    {
        // Arrange
        controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041");
        PowerReading reading = (await Client().ReadAsync(Address())).Reading!;

        // Act
        string? on = await Client().SwitchAsync(Address(), reading, on: true);
        string? off = await Client().SwitchAsync(Address(), reading, on: false);

        // Assert
        on.Should().BeNull();
        off.Should().BeNull();
        controllers.Orders.Should().Equal(
            (Endpoint, "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "On"),
            (Endpoint, "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "ForceOff"));
    }

    [Fact]
    public async Task Switching_SaysWhy_WhenTheControllerTurnsTheOrderAway_OrTakesNoSuchOrder()
    {
        // Arrange
        PretendControllers.Controller controller = controllers.Stand(Endpoint, "11111111-2222-3333-4444-555555550041");
        controller.TheMachine.Takes = ["ForceOff", "ForceRestart"];
        PowerReading reading = (await Client().ReadAsync(Address())).Reading!;
        controller.TurnsOrdersAwayWith = 409;

        // Act
        string? noSuchOrder = await Client().SwitchAsync(Address(), reading, on: true);
        string? turnedAway = await Client().SwitchAsync(Address(), reading, on: false);

        // Assert
        noSuchOrder.Should().Be("The controller does not take an order to switch its machine on; it takes: ForceOff, ForceRestart.");
        turnedAway.Should().Be("The controller refused the order \"ForceOff\" (409): {\"error\":\"busy\"}");
        controllers.Orders.Should().ContainSingle("an order the controller does not take is not sent");
    }
}

/// <summary>
/// The real way to a controller, against a web server on this machine that shows a
/// certificate it made itself, the way controllers do.
/// </summary>
public class RedfishHttpTests : IAsyncLifetime
{
    private WebApplication server = null!;
    private X509Certificate2 certificate = null!;
    private string endpoint = "";
    private readonly List<(string Method, string Path, string? Authorization, string Body)> heard = [];

    public async Task InitializeAsync()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new CertificateRequest("CN=bmc", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));

        server = builder.Build();

        server.Map("/redfish/v1/Systems/1", async (HttpContext context) =>
        {
            using StreamReader reader = new StreamReader(context.Request.Body);
            heard.Add((context.Request.Method, context.Request.Path, context.Request.Headers.Authorization.ToString(), await reader.ReadToEndAsync()));
            return Results.Json(new { PowerState = "On" });
        });

        server.Map("/moved", () => Results.Redirect("/redirected-to"));

        server.Map("/redirected-to", (HttpContext context) =>
        {
            heard.Add((context.Request.Method, context.Request.Path, context.Request.Headers.Authorization.ToString(), ""));
            return Results.Ok();
        });

        server.Map("/huge", () => Results.Text(new string('x', RedfishRules.LongestAnswer + 1)));

        await server.StartAsync();
        endpoint = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        certificate.Dispose();
    }

    private PowerSwitchAddress To(string? pinned) => new PowerSwitchAddress(endpoint, null, "admin", "p:ss wörd", pinned);

    private string ItsFingerprint => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    [Fact]
    public async Task TheFirstTime_WhateverCertificateIsShownIsTaken_AndItsFingerprintComesBack()
    {
        // Act
        RedfishAnswer answer = await RedfishHttp.SendAsync(new RedfishRequest(To(pinned: null), HttpMethod.Get, "/redfish/v1/Systems/1", null), CancellationToken.None);

        // Assert
        answer.Problem.Should().BeNull();
        answer.Status.Should().Be(200);
        answer.Body.Should().Be("{\"powerState\":\"On\"}");
        answer.CertificateFingerprint.Should().Be(ItsFingerprint);

        // The user name and password went along the way every controller takes them.
        heard.Should().ContainSingle().Which.Authorization.Should().Be("Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("admin:p:ss wörd")));
    }

    [Fact]
    public async Task Afterwards_TheCertificateThatWasWrittenDown_IsSpokenTo_AndAnOrderArrivesWhole()
    {
        // Act
        RedfishAnswer answer = await RedfishHttp.SendAsync(
            new RedfishRequest(To(ItsFingerprint), HttpMethod.Post, "/redfish/v1/Systems/1", "{\"ResetType\":\"On\"}"), CancellationToken.None);

        // Assert
        answer.Status.Should().Be(200);
        heard.Should().ContainSingle().Which.Should().Match<(string Method, string Path, string? Authorization, string Body)>(h =>
            h.Method == "POST" && h.Body == "{\"ResetType\":\"On\"}");
    }

    [Fact]
    public async Task AnotherCertificateThanTheOneWrittenDown_IsNotSpokenTo_AndThePasswordIsNeverSent()
    {
        // Act
        RedfishAnswer answer = await RedfishHttp.SendAsync(
            new RedfishRequest(To(new string('0', 64)), HttpMethod.Get, "/redfish/v1/Systems/1", null), CancellationToken.None);

        // Assert
        answer.Status.Should().Be(0);
        answer.Problem.Should().StartWith("What answers at the controller's address shows another certificate than the one it showed when it was added. Nothing was sent to it.");
        answer.CertificateFingerprint.Should().Be(ItsFingerprint, "what it showed instead is there to be compared");
        heard.Should().BeEmpty();
    }

    [Fact]
    public async Task AControllerThatAnswersGoThereInstead_IsNotFollowed()
    {
        // Act
        RedfishAnswer answer = await RedfishHttp.SendAsync(new RedfishRequest(To(ItsFingerprint), HttpMethod.Get, "/moved", null), CancellationToken.None);

        // Assert
        answer.Status.Should().Be(302);
        heard.Should().BeEmpty("the password was not carried on to where it pointed");
    }

    [Fact]
    public async Task AnAnswerLongerThanAnyControllerGives_IsNotRead()
    {
        // Act
        RedfishAnswer answer = await RedfishHttp.SendAsync(new RedfishRequest(To(ItsFingerprint), HttpMethod.Get, "/huge", null), CancellationToken.None);

        // Assert
        answer.Status.Should().Be(0);
        answer.Problem.Should().StartWith("The controller did not answer: ");
    }

    [Fact]
    public async Task NothingAtTheAddress_IsSaidInWords_AndIsNotAnError()
    {
        // Arrange: the server is gone.
        await server.StopAsync();

        // Act
        RedfishAnswer answer = await RedfishHttp.SendAsync(new RedfishRequest(To(ItsFingerprint), HttpMethod.Get, "/redfish/v1/Systems/1", null), CancellationToken.None);

        // Assert
        answer.Status.Should().Be(0);
        answer.Problem.Should().StartWith("The controller did not answer: ");
    }
}

/// <summary>
/// Switching a cluster's machines on and off through their management controllers: what a
/// person does from the Machines panel, and what a cluster that scales by itself does with
/// the machines that are off.
/// </summary>
public partial class TalosClusterServiceTests
{
    private readonly PretendControllers controllers = new();

    private BareMetalPower Power() =>
        new BareMetalPower(testDb.Factory, testDb.CreateVaultService(), Enrolment(), controllers.SendAsync, NullLogger<BareMetalPower>.Instance);

    private TalosEnrolmentFollowUp Pass() =>
        new TalosEnrolmentFollowUp(testDb.Factory, Enrolment(), Autoscaling(), Power(), NullLogger<TalosEnrolmentFollowUp>.Instance);

    private static string ControllerOf(int number) => $"https://10.0.9.{40 + number}";

    private static string UuidOf(int number) => $"11111111-2222-3333-4444-5555555500{40 + number}";

    /// <summary>The controller of machine <paramref name="number"/> stands, and a person adds it. The machine is off unless said otherwise.</summary>
    private async Task<Guid> AController(Guid clusterId, int number, string powerState = "Off", DateTime? at = null)
    {
        controllers.Stand(ControllerOf(number), UuidOf(number), powerState);

        BareMetalOutcome added = await Power().AddAsync(
            tenantId, clusterId, new NewPowerSwitch($"rack 4 unit {number}", ControllerOf(number), null, "admin", "calvin"), at ?? EnrolDay);

        added.Succeeded.Should().BeTrue(added.Message);
        controllers.Heard.Clear();

        return (await Controllers(clusterId)).Single(p => p.Endpoint == ControllerOf(number)).Id;
    }

    private async Task<List<BareMetalPowerSwitch>> Controllers(Guid clusterId) =>
        [.. await Power().ListAsync(tenantId, clusterId)];

    private async Task<BareMetalPowerSwitch> TheController(Guid clusterId, int number) =>
        (await Controllers(clusterId)).Single(p => p.Endpoint == ControllerOf(number));

    private async Task<int> SecretsOf(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.VaultSecrets.CountAsync(s => s.OwnerClusterId == clusterId && s.Name.StartsWith("power-switch-"));
    }

    /// <summary>The machine starts and announces itself, the way one does that was switched on.</summary>
    private async Task<EnrolmentAnswer> Announces(string key, int number, DateTime at, string? uuid = null) =>
        await Enrolment().AnswerAsync(
            key, new MachineAnnouncement(uuid ?? UuidOf(number), $"EK-SERIAL-00{40 + number}", $"52:54:00:09:00:{40 + number}"), AddressOf(number), at);

    private async Task<AutoscalerGroup> TheGroup(string caller, DateTime at) =>
        (await Autoscaling().GroupsAsync(caller, at)).Value!.Single();

    // ──────── A person adds a controller ────────

    [Fact]
    public async Task Adding_AsksTheController_KeepsThePasswordInTheVault_AndWritesDownWhatItShowed()
    {
        // Arrange
        Guid clusterId = await ACluster();
        controllers.Stand(ControllerOf(1), UuidOf(1), "On").Shows = new string('c', 64);

        // Act
        BareMetalOutcome added = await Power().AddAsync(
            tenantId, clusterId, new NewPowerSwitch("  rack 4 unit 1 ", " HTTPS://10.0.9.41/ ", null, " admin ", "calvin"), EnrolDay);

        // Assert: the person is told what was found and which certificate to compare.
        added.Succeeded.Should().BeTrue(added.Message);
        added.Message.Should().Be(
            $"rack 4 unit 1 is switched on. It says its machine has the UUID {UuidOf(1)}. The controller's certificate has the fingerprint {new string('c', 64)}; "
            + "compare it with what the controller's own page shows. From now on EntKube speaks to that certificate only.");

        BareMetalPowerSwitch kept = (await Controllers(clusterId)).Single();
        kept.Name.Should().Be("rack 4 unit 1");
        kept.Endpoint.Should().Be("https://10.0.9.41");
        kept.SystemPath.Should().Be("/redfish/v1/Systems/1", "what the controller said is kept, so it is not asked again");
        kept.CertificateFingerprint.Should().Be(new string('c', 64));
        kept.MachineUuid.Should().Be(UuidOf(1));
        kept.MachineSerial.Should().Be("SN-41");
        kept.State.Should().Be(BareMetalPowerState.On);
        kept.StateSeenAt.Should().Be(EnrolDay);
        kept.AddedAt.Should().Be(EnrolDay);
        kept.MachineId.Should().BeNull();

        // The password is in the vault and nowhere in the row.
        string? secret = await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, clusterId, PowerRules.SecretNameOf(kept.Id));
        secret.Should().Be("{\"user\":\"admin\",\"password\":\"calvin\"}");

        using ApplicationDbContext db = testDb.CreateContext();
        (await db.VaultSecrets.SingleAsync(s => s.Id == kept.CredentialSecretId)).Name.Should().Be(PowerRules.SecretNameOf(kept.Id));
    }

    [Theory]
    [InlineData("", "https://10.0.9.41", null, "admin", "calvin", "Give the machine a name of at most a hundred characters, such as the label on it.")]
    [InlineData("unit 1", "http://10.0.9.41", null, "admin", "calvin", "The controller's address must begin with https://. A password is sent with every question.")]
    [InlineData("unit 1", "https://10.0.9.41", "Systems/1", "admin", "calvin", "Which of the controller's machines this is must be a path on the controller, such as /redfish/v1/Systems/1.")]
    [InlineData("unit 1", "https://10.0.9.41", null, " ", "calvin", "Give the user name and the password the controller takes.")]
    [InlineData("unit 1", "https://10.0.9.41", null, "admin", "", "Give the user name and the password the controller takes.")]
    [InlineData("unit 1", "https://10.0.9.41", null, "admin", "guess", "The controller did not accept the user name and password. Nothing was kept.")]
    [InlineData("unit 1", "https://10.0.9.99", null, "admin", "calvin", "The controller did not answer: No route to host. Nothing was kept.")]
    public async Task Adding_IsRefusedWithTheReason_AndNothingIsKept(string name, string endpoint, string? systemPath, string user, string password, string why)
    {
        // Arrange
        Guid clusterId = await ACluster();
        controllers.Stand(ControllerOf(1), UuidOf(1));

        // Act
        BareMetalOutcome added = await Power().AddAsync(tenantId, clusterId, new NewPowerSwitch(name, endpoint, systemPath, user, password), EnrolDay);

        // Assert
        added.Succeeded.Should().BeFalse();
        added.Message.Should().Be(why);
        (await Controllers(clusterId)).Should().BeEmpty();
        (await SecretsOf(clusterId)).Should().Be(0);
    }

    [Fact]
    public async Task Adding_ANameLongerThanAHundredCharacters_IsRefused_BeforeTheControllerIsAsked()
    {
        // Arrange
        Guid clusterId = await ACluster();
        controllers.Stand(ControllerOf(1), UuidOf(1));

        // Act
        BareMetalOutcome atTheLimit = await Power().AddAsync(tenantId, clusterId, new NewPowerSwitch(new string('n', 101), ControllerOf(1), null, "admin", "calvin"), EnrolDay);

        // Assert
        atTheLimit.Succeeded.Should().BeFalse();
        controllers.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task Adding_TheSameControllerAndMachineTwice_IsRefused_AndAnotherMachineOfTheSameControllerIsNot()
    {
        // Arrange: a chassis with two blades; the first is on the list.
        Guid clusterId = await ACluster();
        PretendControllers.Controller chassis = controllers.Stand(ControllerOf(1), UuidOf(1), "Off", "/redfish/v1/Systems/Blade1");
        chassis.Machines["/redfish/v1/Systems/Blade2"] = new PretendControllers.Machine { Uuid = UuidOf(2) };

        NewPowerSwitch first = new NewPowerSwitch("blade 1", ControllerOf(1), "/redfish/v1/Systems/Blade1", "admin", "calvin");
        (await Power().AddAsync(tenantId, clusterId, first, EnrolDay)).Succeeded.Should().BeTrue();

        // Act
        BareMetalOutcome again = await Power().AddAsync(tenantId, clusterId, first with { Name = "the same blade", Endpoint = "https://10.0.9.41/" }, EnrolDay);
        BareMetalOutcome other = await Power().AddAsync(tenantId, clusterId, first with { Name = "blade 2", SystemPath = "/redfish/v1/Systems/Blade2" }, EnrolDay);

        // Assert
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Be("That controller and machine are on this cluster's list already.");
        other.Succeeded.Should().BeTrue(other.Message);
        (await Controllers(clusterId)).Select(p => p.Name).Should().Equal("blade 1", "blade 2");
        (await SecretsOf(clusterId)).Should().Be(2);
    }

    [Fact]
    public async Task Adding_AControllerThatDoesNotSayWhichMachineItIs_IsTaken_AndThePersonIsToldWhatThatMeans()
    {
        // Arrange
        Guid clusterId = await ACluster();
        controllers.Stand(ControllerOf(1), uuid: null);

        // Act
        BareMetalOutcome added = await Power().AddAsync(tenantId, clusterId, new NewPowerSwitch("unit 1", ControllerOf(1), null, "admin", "calvin"), EnrolDay);

        // Assert
        added.Succeeded.Should().BeTrue();
        added.Message.Should().Contain("It did not say which machine it belongs to, so the machine cannot be recognised when it announces itself: it can be switched by hand, and the cluster will not grow by it by itself.");
    }

    [Fact]
    public async Task Adding_StopsAtAHundredControllers()
    {
        // Arrange: a hundred on the list already.
        Guid clusterId = await ACluster();
        Guid bareMetalId = (await Stored(clusterId)).Id;

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            for (int i = 0; i < PowerRules.MostSwitches; i++)
            {
                db.BareMetalPowerSwitches.Add(new BareMetalPowerSwitch
                {
                    Id = Guid.NewGuid(), BareMetalClusterId = bareMetalId, Name = $"unit {i}", Endpoint = $"https://10.1.0.{i}",
                    SystemPath = "/redfish/v1/Systems/1", CertificateFingerprint = "ff", AddedAt = EnrolDay,
                });
            }

            await db.SaveChangesAsync();
        }

        controllers.Stand(ControllerOf(1), UuidOf(1));

        // Act
        BareMetalOutcome added = await Power().AddAsync(tenantId, clusterId, new NewPowerSwitch("one more", ControllerOf(1), null, "admin", "calvin"), EnrolDay);

        // Assert
        added.Succeeded.Should().BeFalse();
        added.Message.Should().Be("This cluster has 100 controllers on its list, and that is as many as it can have.");
        controllers.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherTenant_CanNeitherAddSeeCheckSwitchNorForgetAControllerOfThisCluster()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);
        Guid stranger = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = stranger, Name = "other", Slug = $"other-{stranger:N}" });
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome added = await Power().AddAsync(stranger, clusterId, new NewPowerSwitch("theirs", ControllerOf(1), null, "admin", "calvin"), EnrolDay);
        IReadOnlyList<BareMetalPowerSwitch> seen = await Power().ListAsync(stranger, clusterId);
        BareMetalOutcome check = await Power().CheckAsync(stranger, clusterId, controllerId, EnrolDay);
        BareMetalOutcome on = await Power().SwitchAsync(stranger, clusterId, controllerId, on: true, EnrolDay);
        BareMetalOutcome forgotten = await Power().ForgetAsync(stranger, clusterId, controllerId);
        await Power().PassAsync(stranger, clusterId, EnrolDay.AddHours(1));
        int switchedOn = await Power().SwitchOnForGrowthAsync(stranger, clusterId, 1, EnrolDay);

        // Assert: refused as if there were nothing there, and the controller heard nothing.
        added.Message.Should().Be("Bare-metal cluster not found.");
        seen.Should().BeEmpty();
        new BareMetalOutcome[] { check, on, forgotten }.Should().OnlyContain(o => !o.Succeeded && o.Message == "That controller is not on this cluster's list.");
        switchedOn.Should().Be(0);
        controllers.Heard.Should().BeEmpty();
        (await Controllers(clusterId)).Should().ContainSingle();
        (await SecretsOf(clusterId)).Should().Be(1);
    }

    // ──────── A person looks, switches and forgets ────────

    [Fact]
    public async Task Checking_AsksAgainWithTheVaultedPassword_AndWritesDownTheAnswer()
    {
        // Arrange: somebody pressed the button on the machine since it was added.
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);
        controllers.At(ControllerOf(1)).TheMachine.PowerState = "On";

        // Act
        BareMetalOutcome checkedNow = await Power().CheckAsync(tenantId, clusterId, controllerId, EnrolDay.AddHours(2));

        // Assert
        checkedNow.Succeeded.Should().BeTrue();
        checkedNow.Message.Should().Be("rack 4 unit 1 is switched on.");
        controllers.Heard.Should().Equal((ControllerOf(1), "GET", "/redfish/v1/Systems/1", "admin", "calvin"));

        BareMetalPowerSwitch kept = await TheController(clusterId, 1);
        kept.State.Should().Be(BareMetalPowerState.On);
        kept.StateSeenAt.Should().Be(EnrolDay.AddHours(2));
        kept.LastError.Should().BeNull();
    }

    [Fact]
    public async Task AControllerThatShowsAnotherCertificateThanWhenItWasAdded_IsNotSpokenTo()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);
        controllers.At(ControllerOf(1)).Shows = new string('e', 64);

        // Act
        BareMetalOutcome checkedNow = await Power().CheckAsync(tenantId, clusterId, controllerId, EnrolDay.AddHours(2));
        BareMetalOutcome on = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: true, EnrolDay.AddHours(2));

        // Assert: said so, nothing ordered, and what is known about the machine is "unknown".
        checkedNow.Succeeded.Should().BeFalse();
        checkedNow.Message.Should().Be("What answers at the controller's address shows another certificate than the one it showed when it was added.");
        on.Succeeded.Should().BeFalse();
        controllers.Orders.Should().BeEmpty();
        controllers.Heard.Should().OnlyContain(h => h.Path == "/redfish/v1/Systems/1", "it was asked with the certificate it must show, and that was all");

        BareMetalPowerSwitch kept = await TheController(clusterId, 1);
        kept.State.Should().Be(BareMetalPowerState.Unknown);
        kept.LastError.Should().Be(checkedNow.Message);
        kept.CertificateFingerprint.Should().Be(new string('a', 64), "the new certificate is not taken without a person adding the controller again");
    }

    [Fact]
    public async Task AControllerThatNamesAnotherMachineLater_IsNotBelievedAboutWhichMachineItIs()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);
        controllers.At(ControllerOf(1)).TheMachine.Uuid = UuidOf(7);

        // Act
        await Power().CheckAsync(tenantId, clusterId, controllerId, EnrolDay.AddHours(2));

        // Assert
        (await TheController(clusterId, 1)).MachineUuid.Should().Be(UuidOf(1));
    }

    [Fact]
    public async Task SwitchingOn_SendsTheOrder_AndAMachineThatIsOnAlreadyIsNotSentOne()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);

        // Act
        BareMetalOutcome on = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: true, EnrolDay.AddMinutes(1));
        BareMetalOutcome again = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: true, EnrolDay.AddMinutes(2));

        // Assert
        on.Succeeded.Should().BeTrue(on.Message);
        on.Message.Should().Be("rack 4 unit 1 was told to switch on. When it starts from an image with this cluster's line it announces itself in a few minutes.");
        again.Succeeded.Should().BeTrue();
        controllers.Orders.Should().Equal((ControllerOf(1), "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "On"));
        (await TheController(clusterId, 1)).State.Should().Be(BareMetalPowerState.On);
    }

    [Fact]
    public async Task SwitchingOff_AMachineNobodyKnowsToBePartOfTheCluster_IsAtOnce()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1, "On");

        // Act
        BareMetalOutcome off = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: false, EnrolDay.AddMinutes(1));

        // Assert
        off.Succeeded.Should().BeTrue(off.Message);
        off.Message.Should().Be("rack 4 unit 1 was switched off.");
        controllers.Orders.Should().Equal((ControllerOf(1), "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "ForceOff"));
        (await TheController(clusterId, 1)).State.Should().Be(BareMetalPowerState.Off);
    }

    [Fact]
    public async Task SwitchingOff_AMachineThatIsPartOfTheCluster_IsRefused_AndSwitchingItOnIsNot()
    {
        // Arrange: machine 1 has a controller, announced itself, was accepted and joined.
        (Guid clusterId, string key, _) = await AScalingCluster();
        Guid controllerId = await AController(clusterId, 1, "On");
        await AWorkerWithAController(clusterId, key, 1);

        // Act
        BareMetalOutcome off = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: false, EnrolDay.AddMinutes(30));

        // Assert
        off.Succeeded.Should().BeFalse();
        off.Message.Should().Be(
            "rack 4 unit 1 is the machine at 10.0.0.41, which is part of the cluster. Switching it off here would cut it off in the middle of its work. Remove it from the cluster first.");
        controllers.Orders.Should().BeEmpty();
        controllers.Heard.Should().BeEmpty("it is refused before the controller is asked anything");
    }

    [Fact]
    public async Task AnOrderTheControllerTurnsAway_IsSaidToThePerson_AndLeftOnTheRow()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);
        controllers.At(ControllerOf(1)).TurnsOrdersAwayWith = 409;

        // Act
        BareMetalOutcome on = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: true, EnrolDay.AddMinutes(1));

        // Assert
        on.Succeeded.Should().BeFalse();
        on.Message.Should().Be("The controller refused the order \"On\" (409): {\"error\":\"busy\"}");

        BareMetalPowerSwitch kept = await TheController(clusterId, 1);
        kept.LastError.Should().Be(on.Message);
        kept.State.Should().Be(BareMetalPowerState.Off, "it is as the controller last said it was");
    }

    [Fact]
    public async Task Forgetting_TakesTheControllerOffTheList_AndItsPasswordOutOfTheVault_AndLeavesTheMachineAlone()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1, "On");
        await AController(clusterId, 2);

        // Act
        BareMetalOutcome forgotten = await Power().ForgetAsync(tenantId, clusterId, controllerId);

        // Assert
        forgotten.Succeeded.Should().BeTrue();
        forgotten.Message.Should().Be("rack 4 unit 1's controller is off the list and its password is out of the vault. The machine was left as it is.");
        (await Controllers(clusterId)).Select(p => p.Endpoint).Should().Equal(ControllerOf(2));
        (await SecretsOf(clusterId)).Should().Be(1);
        (await testDb.CreateVaultService().GetClusterSecretValueAsync(tenantId, clusterId, PowerRules.SecretNameOf(controllerId))).Should().BeNull();
        controllers.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task AControllerWhosePasswordIsNoLongerInTheVault_IsNotAsked_AndThePersonIsToldWhatToDo()
    {
        // Arrange
        Guid clusterId = await ACluster();
        Guid controllerId = await AController(clusterId, 1);
        await testDb.CreateVaultService().DeleteSecretAsync(tenantId, (await TheController(clusterId, 1)).CredentialSecretId);

        // Act
        BareMetalOutcome on = await Power().SwitchAsync(tenantId, clusterId, controllerId, on: true, EnrolDay.AddMinutes(1));

        // Assert
        on.Succeeded.Should().BeFalse();
        on.Message.Should().Be("The user name and password for rack 4 unit 1's controller are not in the vault. Forget the controller here and add it again.");
        controllers.Heard.Should().BeEmpty();
    }

    // ──────── A cluster that scales by itself grows by machines that are off ────────

    /// <summary>
    /// Machine <paramref name="number"/>, whose controller is on the list, announces itself,
    /// is accepted, takes its configuration and joins. The pass comes by while it is on its
    /// way in, which is when it learns which controller is whose.
    /// </summary>
    private async Task<string> AWorkerWithAController(Guid clusterId, string key, int number)
    {
        await Announces(key, number, EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single(w => w.Address == AddressOf(number)).Id;
        (await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay)).Succeeded.Should().BeTrue();
        (await Announces(key, number, EnrolDay)).Kind.Should().Be(EnrolmentAnswerKind.Configuration);

        machines.Running(AddressOf(number));
        await Pass().RunOnceAsync(EnrolDay);

        machines.Asked.Clear();
        controllers.Heard.Clear();
        return AutoscalingRules.ProviderIdOf(waitingId);
    }

    [Fact]
    public async Task TheGroup_CanGrowByTheMachinesThatAreOff_AsWellAsByTheOnesThatWait()
    {
        // Arrange: one waits, two are off, one controller's machine is on and has not announced itself.
        (Guid clusterId, string key, string caller) = await AScalingCluster(smallest: 0, largest: 10);
        await AMachineThatWaits(clusterId, key, 5);
        await AController(clusterId, 1);
        await AController(clusterId, 2);
        await AController(clusterId, 3, "On");

        // Act
        AutoscalerGroup group = await TheGroup(caller, EnrolDay);

        // Assert
        group.Largest.Should().Be(3);
        group.Note.Should().Be("0 workers that announced themselves, 1 more waiting, 2 switched off; kept between 0 and 10");
    }

    [Fact]
    public async Task AMachine_IsNotCountedAsOneToSwitchOn_WhenItsControllerFailedLastTime_OrDidNotSayWhichMachineItIs()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster(smallest: 0, largest: 10);
        Guid failing = await AController(clusterId, 1);
        controllers.Stand(ControllerOf(2), uuid: null);
        (await Power().AddAsync(tenantId, clusterId, new NewPowerSwitch("nameless", ControllerOf(2), null, "admin", "calvin"), EnrolDay)).Succeeded.Should().BeTrue();
        await AController(clusterId, 3);

        controllers.At(ControllerOf(1)).DoesNotAnswer = "Connection refused";
        await Power().CheckAsync(tenantId, clusterId, failing, EnrolDay.AddMinutes(1));

        // Act
        AutoscalerGroup group = await TheGroup(caller, EnrolDay.AddMinutes(1));

        // Assert
        group.Largest.Should().Be(1);
    }

    [Fact]
    public async Task Growing_WhenNothingWaits_SwitchesOnTheMachineThatWasAddedFirst_AndItIsOnItsWayFromThen()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        Guid second = await AController(clusterId, 2, at: EnrolDay.AddMinutes(-1));
        Guid first = await AController(clusterId, 1, at: EnrolDay.AddMinutes(-2));

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay.AddMinutes(1));

        // Assert: one order, to the first.
        grown.Kind.Should().Be(AutoscalerReplyKind.Done, grown.Message);
        grown.Value.Should().Be(1);
        controllers.Orders.Should().Equal((ControllerOf(1), "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "On"));
        (await TheController(clusterId, 1)).SwitchedOnForGrowthAt.Should().Be(EnrolDay.AddMinutes(1));
        (await TheController(clusterId, 2)).SwitchedOnForGrowthAt.Should().BeNull();

        // The autoscaler sees it as a machine on its way, under a name of its own, and counts it.
        (await Autoscaling().MachinesAsync(caller, Group, EnrolDay.AddMinutes(1))).Value.Should().Equal(
            new AutoscalerMachine($"entkube://switch-{first:D}", AutoscalerMachineState.Coming));
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(1))).Value.Should().Be(1);
        (await Autoscaling().GroupOfAsync(caller, $"entkube://switch-{first:D}", EnrolDay.AddMinutes(1))).Value.Should().Be(Group);

        // And it can still grow by the other, and not by this one twice.
        AutoscalerGroup group = await TheGroup(caller, EnrolDay.AddMinutes(1));
        group.Largest.Should().Be(2);
        second.Should().NotBe(first);
    }

    [Fact]
    public async Task Growing_TakesTheMachinesThatWaitFirst_AndSwitchesOnOnlyForTheRest()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 5);
        await AController(clusterId, 1, at: EnrolDay.AddMinutes(-2));
        await AController(clusterId, 2, at: EnrolDay.AddMinutes(-1));

        // Act
        AutoscalerReply<int> one = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay);
        int ordersAfterOne = controllers.Orders.Count;
        AutoscalerReply<int> two = await Autoscaling().GrowAsync(caller, Group, 2, EnrolDay);

        // Assert
        one.Value.Should().Be(1);
        ordersAfterOne.Should().Be(0, "a machine waited, so none was switched on");
        two.Value.Should().Be(2);
        controllers.Orders.Select(o => o.Endpoint).Should().Equal(ControllerOf(1), ControllerOf(2));
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay)).Value.Should().Be(3);
    }

    [Fact]
    public async Task Growing_ByMoreThanWait_AcceptsTheOnesThatWait_AndSwitchesOnOnlyAsManyAsAreMissing()
    {
        // Arrange: one waits, two are off, and two are asked for.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 5);
        await AController(clusterId, 1, at: EnrolDay.AddMinutes(-2));
        await AController(clusterId, 2, at: EnrolDay.AddMinutes(-1));

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 2, EnrolDay);

        // Assert: the one that waited, and one machine switched on. The other stays off.
        grown.Value.Should().Be(2);
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().Be(EnrolDay);
        controllers.Orders.Select(o => o.Endpoint).Should().Equal(ControllerOf(1));
        controllers.At(ControllerOf(2)).TheMachine.PowerState.Should().Be("Off");
    }

    [Fact]
    public async Task Growing_PassesOverAMachineWhoseControllerDoesNotDoAsTold_AndSwitchesOnTheNext()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        await AController(clusterId, 1, at: EnrolDay.AddMinutes(-2));
        await AController(clusterId, 2, at: EnrolDay.AddMinutes(-1));
        controllers.At(ControllerOf(1)).TurnsOrdersAwayWith = 500;

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay);

        // Assert
        grown.Value.Should().Be(1);
        (await TheController(clusterId, 1)).SwitchedOnForGrowthAt.Should().BeNull();
        (await TheController(clusterId, 1)).LastError.Should().StartWith("The controller refused the order \"On\" (500)");
        (await TheController(clusterId, 2)).SwitchedOnForGrowthAt.Should().Be(EnrolDay);

        // The one that did not do as told is not counted on until its controller has answered again.
        (await TheGroup(caller, EnrolDay)).Largest.Should().Be(1);
    }

    [Fact]
    public async Task Growing_IsRefused_WhenNothingWaitsAndNoControllerDoesAsTold()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        await AController(clusterId, 1);
        controllers.At(ControllerOf(1)).DoesNotAnswer = "Connection refused";

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay);

        // Assert
        grown.Kind.Should().Be(AutoscalerReplyKind.Refused);
        grown.Message.Should().Be("None of the machines that wait could be accepted, and none could be switched on. The log says why for each.");
    }

    [Fact]
    public async Task TheMachineThatWasSwitchedOn_IsAcceptedWithoutAPerson_WhenItAnnouncesItself_AndIsCountedOnce()
    {
        // Arrange: the autoscaler asked, machine 1 was switched on, and it has started.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        Guid controllerId = await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);

        (await Announces(key, 1, EnrolDay.AddMinutes(3))).Kind.Should().Be(EnrolmentAnswerKind.Wait);

        // While it waits for the pass it is one machine on its way, not two, and not one more to take.
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(3))).Value.Should().Be(1);
        (await TheGroup(caller, EnrolDay.AddMinutes(3))).Largest.Should().Be(1);

        // Act: the background task comes by, and the machine asks again.
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(3));
        EnrolmentAnswer answer = await Announces(key, 1, EnrolDay.AddMinutes(4));

        // Assert: it was accepted, as a person would have, and got its configuration.
        answer.Kind.Should().Be(EnrolmentAnswerKind.Configuration);

        BareMetalPowerSwitch kept = await TheController(clusterId, 1);
        kept.SwitchedOnForGrowthAt.Should().BeNull();
        kept.State.Should().Be(BareMetalPowerState.On);

        // From here it is a machine on its way in like any other, under the name its node will carry.
        BareMetalMachine machine = (await Stored(clusterId)).Machines.Single(m => m.Address == AddressOf(1));
        (await Autoscaling().MachinesAsync(caller, Group, EnrolDay.AddMinutes(4))).Value.Should().Equal(
            new AutoscalerMachine(machine.ProviderId!, AutoscalerMachineState.Coming));
        machine.ProviderId.Should().NotBe($"entkube://switch-{controllerId:D}");

        // And the next pass learns that this controller's machine is that machine.
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(4));
        (await TheController(clusterId, 1)).MachineId.Should().Be(machine.Id);
    }

    [Fact]
    public async Task AMachineThatAnnouncesItselfWithTheFirstGroupsOfItsUuidBackwards_IsStillTheOneThatWasSwitchedOn()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);

        // Act: 11111111-2222-3333 is the same backwards, so use the controller's word for another reading.
        controllers.At(ControllerOf(1)).TheMachine.Uuid = "aabbccdd-eeff-0011-4444-555555550041";

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            await db.BareMetalPowerSwitches.ExecuteUpdateAsync(set => set.SetProperty(p => p.MachineUuid, "aabbccdd-eeff-0011-4444-555555550041"));
        }

        await Announces(key, 1, EnrolDay.AddMinutes(3), uuid: "ddccbbaa-ffee-1100-4444-555555550041");
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(3));

        // Assert
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().Be(EnrolDay.AddMinutes(3));
    }

    [Fact]
    public async Task AnotherMachineThatAnnouncesItselfMeanwhile_IsNotTakenForTheOneThatWasSwitchedOn()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);

        // Act: machine 6 starts, which nobody switched on.
        await Announces(key, 6, EnrolDay.AddMinutes(3));
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(3));

        // Assert: it waits to be asked for like any machine, and machine 1 is still awaited.
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().BeNull();
        (await TheController(clusterId, 1)).SwitchedOnForGrowthAt.Should().Be(EnrolDay);
    }

    [Fact]
    public async Task AMachineThatWasSwitchedOnAndDidNotAnnounceItselfInTenMinutes_IsSwitchedOffAgain_WithTheReasonOnItsRow()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);
        controllers.Orders.Clear();

        // Act: at ten minutes it is still given time; a second later it is not.
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(10));
        int ordersInTime = controllers.Orders.Count;
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(10).AddSeconds(1));

        // Assert
        ordersInTime.Should().Be(0);
        controllers.Orders.Should().Equal((ControllerOf(1), "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "ForceOff"));

        BareMetalPowerSwitch kept = await TheController(clusterId, 1);
        kept.SwitchedOnForGrowthAt.Should().BeNull();
        kept.State.Should().Be(BareMetalPowerState.Off);
        kept.LastError.Should().Be(
            "It was switched on because the cluster needed one more machine, and did not announce itself within ten minutes, so it was switched off again. Does it start from an image with this cluster's line in it?");

        // It is no longer on its way, and not one to try again until a person has looked:
        // the pass asking the controller how the machine is does not count as looking.
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(11))).Value.Should().Be(0);
        (await TheGroup(caller, EnrolDay.AddMinutes(11))).Largest.Should().Be(0);

        await Pass().RunOnceAsync(EnrolDay.AddMinutes(30));
        (await TheController(clusterId, 1)).StateSeenAt.Should().Be(EnrolDay.AddMinutes(30));
        (await TheController(clusterId, 1)).LastError.Should().Be(kept.LastError);
        (await TheGroup(caller, EnrolDay.AddMinutes(30))).Largest.Should().Be(0);

        // A person checks it, and the cluster may grow by it again.
        (await Power().CheckAsync(tenantId, clusterId, kept.Id, EnrolDay.AddMinutes(31))).Succeeded.Should().BeTrue();
        (await TheController(clusterId, 1)).LastError.Should().BeNull();
        (await TheGroup(caller, EnrolDay.AddMinutes(31))).Largest.Should().Be(1);
    }

    [Fact]
    public async Task GivingUp_OnAMachineThatWasSwitchedOn_SwitchesItOffAgain_TheOneAskedForLastFirst()
    {
        // Arrange: one accepted at :00, one switched on at :01.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 5);
        await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay.AddMinutes(1))).Value.Should().Be(1);
        controllers.Orders.Clear();

        // Act
        AutoscalerReply<int> tooMany = await Autoscaling().GiveUpOnAsync(caller, Group, 3, EnrolDay.AddMinutes(2));
        AutoscalerReply<int> one = await Autoscaling().GiveUpOnAsync(caller, Group, 1, EnrolDay.AddMinutes(2));

        // Assert
        tooMany.Kind.Should().Be(AutoscalerReplyKind.Refused);
        tooMany.Message.Should().Be("2 machines are on their way and have not come yet; that is how many can be given up on, and 3 was asked.");
        one.Value.Should().Be(1);
        controllers.Orders.Should().Equal((ControllerOf(1), "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "ForceOff"));
        (await TheController(clusterId, 1)).SwitchedOnForGrowthAt.Should().BeNull();
        (await TheController(clusterId, 1)).LastError.Should().BeNull("the autoscaler changed its mind; nothing went wrong");
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().Be(EnrolDay, "the one accepted earlier is still on its way");
        (await TheGroup(caller, EnrolDay.AddMinutes(2))).Largest.Should().Be(2, "and the machine that is off again can be switched on again");
    }

    [Fact]
    public async Task TakingOut_AMachineThatWasSwitchedOnAndHasNotCome_SwitchesItOffAgain()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        Guid controllerId = await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);
        controllers.Orders.Clear();

        // Act
        AutoscalerReply<int> takenOut = await Autoscaling().TakeOutAsync(caller, Group, [$"entkube://switch-{controllerId:D}"], EnrolDay.AddMinutes(1));

        // Assert
        takenOut.Kind.Should().Be(AutoscalerReplyKind.Done, takenOut.Message);
        takenOut.Value.Should().Be(1);
        controllers.Orders.Select(o => o.Order).Should().Equal("ForceOff");
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(1))).Value.Should().Be(0);
    }

    [Fact]
    public async Task WhenTheClusterStopsScalingByItself_AMachineThatWasSwitchedOnForItIsSwitchedOffAgain()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        await AController(clusterId, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Value.Should().Be(1);
        (await Autoscaling().TurnOffAsync(tenantId, clusterId)).Succeeded.Should().BeTrue();
        controllers.Orders.Clear();

        // Act
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(1));

        // Assert
        controllers.Orders.Select(o => o.Order).Should().Equal("ForceOff");
        (await TheController(clusterId, 1)).SwitchedOnForGrowthAt.Should().BeNull();
    }

    // ──────── A machine the autoscaler had taken out is switched off ────────

    /// <summary>A scaling cluster with two workers that have controllers; the autoscaler has had the first taken out and it has been wiped.</summary>
    private async Task<(Guid ClusterId, string Key, string Caller, DateTime TakenOutAt)> AWorkerWithAControllerWasTakenOut()
    {
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AController(clusterId, 1, "On");
        await AController(clusterId, 2, "On");
        string first = await AWorkerWithAController(clusterId, key, 1);
        await AWorkerWithAController(clusterId, key, 2);

        DateTime takenOutAt = EnrolDay.AddHours(1);
        (await Autoscaling().TakeOutAsync(caller, Group, [first], takenOutAt)).Value.Should().Be(1);
        await Pass().RunOnceAsync(takenOutAt);

        (await Stored(clusterId)).Machines.Select(m => m.Address).Should().NotContain(AddressOf(1));
        controllers.Heard.Clear();
        return (clusterId, key, caller, takenOutAt);
    }

    [Fact]
    public async Task AMachineTheAutoscalerHadTakenOut_IsSwitchedOff_OnceItHasBeenWipedAndStartedAnew()
    {
        // Arrange
        (Guid clusterId, string key, string caller, DateTime takenOutAt) = await AWorkerWithAControllerWasTakenOut();
        (await TheController(clusterId, 1)).SwitchOffSince.Should().BeCloseTo(takenOutAt, TimeSpan.FromSeconds(30));

        // Act: nothing is ordered while it is being wiped.
        await Pass().RunOnceAsync(takenOutAt.AddMinutes(1));
        controllers.Orders.Should().BeEmpty();

        // It has started anew and announces itself. It is not a machine to take in: it is about to be off.
        await Announces(key, 1, takenOutAt.AddMinutes(2));
        (await TheGroup(caller, takenOutAt.AddMinutes(2))).Largest.Should().Be(1);

        await Pass().RunOnceAsync(takenOutAt.AddMinutes(2));

        // Assert: off, off the list of machines that wait, and nobody's machine again.
        controllers.Orders.Should().Equal((ControllerOf(1), "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "ForceOff"));
        (await WaitingAt(clusterId)).Should().BeEmpty();

        BareMetalPowerSwitch kept = await TheController(clusterId, 1);
        kept.State.Should().Be(BareMetalPowerState.Off);
        kept.SwitchOffSince.Should().BeNull();
        kept.MachineId.Should().BeNull();

        // The cluster can grow by it again, and the other worker was never touched.
        (await TheGroup(caller, takenOutAt.AddMinutes(3))).Largest.Should().Be(2);
        controllers.At(ControllerOf(2)).TheMachine.PowerState.Should().Be("On");
        (await TheController(clusterId, 2)).SwitchOffSince.Should().BeNull("only the machine that was taken out is to be switched off");
    }

    [Fact]
    public async Task AMachineThatWasTakenOutAndNeverAnnouncedItselfAgain_IsSwitchedOffWhenTheTimeForAWipeIsUp()
    {
        // Arrange
        (Guid clusterId, _, _, DateTime takenOutAt) = await AWorkerWithAControllerWasTakenOut();

        // Act
        await Pass().RunOnceAsync(takenOutAt.AddMinutes(9));
        int ordersInTime = controllers.Orders.Count;
        await Pass().RunOnceAsync(takenOutAt.AddMinutes(11));

        // Assert
        ordersInTime.Should().Be(0);
        controllers.Orders.Select(o => (o.Endpoint, o.Order)).Should().Equal((ControllerOf(1), "ForceOff"));
        (await TheController(clusterId, 1)).SwitchOffSince.Should().BeNull();
    }

    [Fact]
    public async Task AMachineThatWasTakenOut_StaysOn_WhenItWasTakenBackInBeforeItWasSwitchedOff()
    {
        // Arrange: it started anew, and the autoscaler's next wish came before the pass.
        (Guid clusterId, string key, _, DateTime takenOutAt) = await AWorkerWithAControllerWasTakenOut();
        await Announces(key, 1, takenOutAt.AddMinutes(2));
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;
        (await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, takenOutAt.AddMinutes(2))).Succeeded.Should().BeTrue();

        // Act
        await Pass().RunOnceAsync(takenOutAt.AddMinutes(2));

        // Assert
        controllers.Orders.Should().BeEmpty();
        (await TheController(clusterId, 1)).SwitchOffSince.Should().BeNull();
        (await WaitingAt(clusterId)).Should().ContainSingle();
    }

    [Fact]
    public async Task SwitchingOffAfterATakeout_IsTriedAgainOnTheNextPass_WhenTheControllerDidNotAnswer()
    {
        // Arrange
        (Guid clusterId, string key, _, DateTime takenOutAt) = await AWorkerWithAControllerWasTakenOut();
        await Announces(key, 1, takenOutAt.AddMinutes(2));
        controllers.At(ControllerOf(1)).DoesNotAnswer = "Connection refused";

        // Act
        await Pass().RunOnceAsync(takenOutAt.AddMinutes(2));
        BareMetalPowerSwitch afterTheFirst = await TheController(clusterId, 1);

        controllers.At(ControllerOf(1)).DoesNotAnswer = null;
        await Pass().RunOnceAsync(takenOutAt.AddMinutes(3));

        // Assert
        afterTheFirst.SwitchOffSince.Should().NotBeNull("it is still to be switched off");
        afterTheFirst.LastError.Should().Be("The controller did not answer: Connection refused");
        controllers.Orders.Select(o => o.Order).Should().Equal("ForceOff");
        (await TheController(clusterId, 1)).SwitchOffSince.Should().BeNull();
        (await TheController(clusterId, 1)).LastError.Should().BeNull();
    }

    [Fact]
    public async Task AMachineAPersonRemoved_IsNotSwitchedOff_BecauseOnlyTheAutoscalersTakeoutsAre()
    {
        // Arrange
        (Guid clusterId, string key, _) = await AScalingCluster();
        await AController(clusterId, 1, "On");
        await AWorkerWithAController(clusterId, key, 1);
        Guid machineId = (await Stored(clusterId)).Machines.Single(m => m.Address == AddressOf(1)).Id;

        // Act
        (await Build().RemoveMachineAsync(tenantId, clusterId, machineId, withoutSnapshot: false)).Succeeded.Should().BeTrue();
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(30));
        await Pass().RunOnceAsync(EnrolDay.AddHours(2));

        // Assert: left on, and no longer said to be that machine.
        controllers.Orders.Should().BeEmpty();
        (await TheController(clusterId, 1)).MachineId.Should().BeNull();
    }

    // ──────── Keeping what is known fresh ────────

    [Fact]
    public async Task ThePass_AsksAgainHowTheMachinesAre_OnlyForAClusterThatScales_OnlyWhenTheAnswerIsOld_AndAFewAtATime()
    {
        // Arrange: seven controllers on a cluster that scales, one on a cluster that does not.
        (Guid scaling, _, _) = await AScalingCluster();

        for (int number = 1; number <= 7; number++)
        {
            await AController(scaling, number);
        }

        // Act
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(5));
        int askedWhileFresh = controllers.Heard.Count;

        await Pass().RunOnceAsync(EnrolDay.AddMinutes(5).AddSeconds(1));
        int askedInOnePass = controllers.Heard.Count;

        await Pass().RunOnceAsync(EnrolDay.AddMinutes(5).AddSeconds(2));

        // Assert
        askedWhileFresh.Should().Be(0);
        askedInOnePass.Should().Be(PowerRules.AskedPerPass);
        controllers.Heard.Select(h => h.Endpoint).Distinct().Should().HaveCount(7, "the next pass asked the ones that were left");
        controllers.Heard.Should().HaveCount(7);
    }

    [Fact]
    public async Task ThePass_AsksNothing_OfAClusterThatDoesNotScaleByItself()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AController(clusterId, 1);

        // Act
        await Pass().RunOnceAsync(EnrolDay.AddDays(1));

        // Assert
        controllers.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task AMachineSomebodySwitchedOffAtTheMachine_BecomesOneTheClusterCanGrowBy_WhenThePassHasAsked()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();
        await AController(clusterId, 1, "On");
        (await TheGroup(caller, EnrolDay)).Largest.Should().Be(0);
        controllers.At(ControllerOf(1)).TheMachine.PowerState = "Off";

        // Act
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(6));

        // Assert
        (await TheGroup(caller, EnrolDay.AddMinutes(6))).Largest.Should().Be(1);
    }
}
