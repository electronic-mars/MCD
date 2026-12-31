using Mcd.Core.Settings;
using Mcd.Interop.AppBar;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Mcd.Tests.Settings;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mcd-settings-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SettingsSurviveARoundTrip()
    {
        using (SettingsService first = Open())
        {
            first.Commit(
                first.Current with
                {
                    App = first.Current.App with { Theme = "dark", Language = "ru-RU" },
                    Monitors =
                    [
                        new MonitorConfig
                        {
                            StableId = "abc123",
                            FriendlyName = "LG ULTRAGEAR",
                            Edge = AppBarEdge.Left,
                            Density = DockDensity.Compact,
                            LastSeenUtc = DateTimeOffset.UnixEpoch,
                        },
                    ],
                },
                WriteReason.UserAction);

            first.Flush();
        }

        using SettingsService second = Open();

        second.Current.App.Theme.ShouldBe("dark");
        second.Current.App.Language.ShouldBe("ru-RU");
        second.Current.Monitors.Single().Edge.ShouldBe(AppBarEdge.Left);
        second.Current.Monitors.Single().Density.ShouldBe(DockDensity.Compact);
    }

    [Fact]
    public void AHiddenWidgetStaysHiddenAndAnOldFileHidesNothing()
    {
        using (SettingsService first = Open())
        {
            first.Commit(
                first.Current with
                {
                    Monitors =
                    [
                        new MonitorConfig
                        {
                            StableId = "x",
                            Widgets =
                            [
                                WidgetConfig.New("mcd.clock") with { Hidden = true, Cell = 7 },
                                WidgetConfig.New("mcd.sound"),
                            ],
                        },
                    ],
                },
                WriteReason.UserAction);

            first.Flush();
        }

        // Said only of the one that is: a file without the word, which is
        // every file written before there was one, hides nothing.
        Config().Split("\"hidden\"").Length.ShouldBe(2);

        using SettingsService second = Open();

        second.Current.Monitors.Single().Widgets
            .Select(w => (w.TypeId, w.Hidden, w.Cell))
            .ShouldBe([("mcd.clock", true, 7), ("mcd.sound", false, -1)]);
    }

    [Fact]
    public void EnumsAreStoredByNameSoTheFileStaysReadable()
    {
        using (SettingsService service = Open())
        {
            service.Commit(
                service.Current with
                {
                    Monitors = [new MonitorConfig { StableId = "x", Edge = AppBarEdge.Right }],
                },
                WriteReason.UserAction);

            service.Flush();
        }

        // Numbers here would mean that reordering the enum silently moves every
        // user's dock to a different edge.
        Config().ShouldContain("\"Right\"");
    }

    [Fact]
    public void KeysWeDoNotRecogniseAreDropped()
    {
        Write("""
        {
          "schemaVersion": 1,
          "app": { "theme": "dark", "somethingFromTheFuture": 42 },
          "leftoverSection": { "anything": true }
        }
        """);

        using SettingsService service = Open();
        service.Current.App.Theme.ShouldBe("dark");

        service.Commit(service.Current with { App = service.Current.App with { Theme = "light" } },
            WriteReason.UserAction);
        service.Flush();

        Config().ShouldNotContain("leftoverSection");
        Config().ShouldNotContain("somethingFromTheFuture");
    }

    [Fact]
    public void AnUnreadableFileIsSetAsideAndTheDockStillStarts()
    {
        Write("{ this is not json");

        using SettingsService service = Open();

        service.Current.ShouldBe(SettingsDefaults.Model);
        Directory.GetFiles(_dir, "config.corrupt-*.json").ShouldNotBeEmpty();
    }

    [Fact]
    public void AnUnreadableFileFallsBackToTheBackup()
    {
        using (SettingsService service = Open())
        {
            service.Commit(service.Current with { App = service.Current.App with { Theme = "dark" } },
                WriteReason.UserAction);
            service.Flush();

            // A second write rolls the first file into config.bak.
            service.Commit(service.Current with { App = service.Current.App with { Theme = "light" } },
                WriteReason.UserAction);
            service.Flush();
        }

        Write("truncated");

        using SettingsService recovered = Open();
        recovered.Current.App.Theme.ShouldBe("dark");
    }

    [Fact]
    public void CommittingTheSameValueTwiceDoesNotWriteTwice()
    {
        using SettingsService service = Open();

        SettingsModel model = service.Current with { App = service.Current.App with { Theme = "dark" } };
        service.Commit(model, WriteReason.UserAction);
        service.Flush();

        DateTime written = File.GetLastWriteTimeUtc(Path.Combine(_dir, "config.json"));

        service.Commit(model with { }, WriteReason.TopologyReconcile);
        service.Flush();

        File.GetLastWriteTimeUtc(Path.Combine(_dir, "config.json")).ShouldBe(written);
    }

    [Fact]
    public void AChosenIconSurvivesARestart()
    {
        using (SettingsService service = Open())
        {
            service.Commit(
                service.Current with
                {
                    App = service.Current.App with
                    {
                        Icons = service.Current.App.Icons.SetItem("cpu", "Rocket"),
                    },
                },
                WriteReason.UserAction);

            service.Flush();
        }

        using SettingsService again = Open();

        again.Current.App.Icons["cpu"].ShouldBe("Rocket");
    }

    [Fact]
    public void UndoTouchesOnlyWhatTheChangeTouched()
    {
        using SettingsService service = Open();

        service.Commit(
            service.Current with
            {
                Monitors =
                [
                    new MonitorConfig { StableId = "one", Widgets = [] },
                    new MonitorConfig { StableId = "two", Widgets = [] },
                ],
            },
            WriteReason.UserAction);

        // A person changes the first screen's bar...
        service.Commit(
            service.Current with
            {
                Monitors =
                [
                    service.Current.Monitors[0] with { Edge = AppBarEdge.Left },
                    service.Current.Monitors[1],
                ],
            },
            WriteReason.UserAction,
            "the edge");

        // ...and afterwards the second bar writes down where it settled its
        // widgets, which nobody asked for and nobody can undo.
        service.Commit(
            service.Current with
            {
                Monitors =
                [
                    service.Current.Monitors[0],
                    service.Current.Monitors[1] with
                    {
                        Widgets = [WidgetConfig.New("mcd.cpu") with { Cell = 4 }],
                    },
                ],
            },
            WriteReason.WidgetConfig);

        service.Undo().ShouldBeTrue();

        // The edge is back, and the second bar's own bookkeeping survived.
        service.Current.Monitors[0].Edge.ShouldBe(new MonitorConfig().Edge);
        service.Current.Monitors[1].Widgets.Single().Cell.ShouldBe(4);
    }

    [Fact]
    public void OneHandOnASliderIsOneThingToTakeBack()
    {
        using SettingsService service = Open();
        string first = service.Current.App.BackdropColour;

        foreach (string colour in new[] { "#E0202020", "#C0202020", "#A0202020" })
        {
            service.Commit(
                service.Current with { App = service.Current.App with { BackdropColour = colour } },
                WriteReason.UserAction,
                "changing the colour");
        }

        service.Undo().ShouldBeTrue();

        service.Current.App.BackdropColour.ShouldBe(first);
        service.CanUndo.ShouldBeFalse();
    }

    [Fact]
    public void AChangeThatChangesNothingIsNotOneToTakeBack()
    {
        using SettingsService service = Open();

        // The same settings, made again: new lists of the same things.
        bool changed = service.Commit(
            service.Current with { Monitors = [.. service.Current.Monitors] },
            WriteReason.UserAction,
            "choosing the edge it already has");

        changed.ShouldBeFalse();
        service.CanUndo.ShouldBeFalse();
    }

    [Fact]
    public void UndoTakesBackALayoutTheBarHasSinceSettled()
    {
        using SettingsService service = Open();

        service.Commit(
            service.Current with
            {
                Monitors = [new MonitorConfig { StableId = "one", Widgets = [new WidgetConfig { InstanceId = "a", Cell = 3 }] }],
            },
            WriteReason.UserAction);

        // The default bar put back: nothing placed yet...
        service.Commit(
            service.Current with
            {
                Monitors = [service.Current.Monitors[0] with { Widgets = [new WidgetConfig { InstanceId = "b", Cell = -2 }] }],
            },
            WriteReason.UserAction,
            "restoring the default bar");

        // ...until the bar writes down where it put it.
        service.Commit(
            service.Current with
            {
                Monitors = [service.Current.Monitors[0] with { Widgets = [new WidgetConfig { InstanceId = "b", Cell = 40 }] }],
            },
            WriteReason.WidgetConfig);

        service.Undo().ShouldBeTrue();

        service.Current.Monitors[0].Widgets.Single().InstanceId.ShouldBe("a");
        service.CanUndo.ShouldBeFalse();
    }

    [Fact]
    public void AForgottenScreenComesBackWithItsBar()
    {
        using SettingsService service = Open();

        service.Commit(
            service.Current with
            {
                Monitors =
                [
                    new MonitorConfig { StableId = "one" },
                    new MonitorConfig { StableId = "gone", Edge = AppBarEdge.Top },
                ],
            },
            WriteReason.UserAction);

        service.Commit(
            service.Current with
            {
                Monitors = [.. service.Current.Monitors.Where(m => m.StableId != "gone")],
            },
            WriteReason.UserAction,
            "a screen forgotten");

        service.Undo().ShouldBeTrue();

        service.Current.Monitors
            .Single(m => m.StableId == "gone").Edge.ShouldBe(AppBarEdge.Top);
    }

    [Fact]
    public void UndoLeavesAScreenThatArrivedAfterwardsAlone()
    {
        using SettingsService service = Open();

        service.Commit(
            service.Current with { Monitors = [new MonitorConfig { StableId = "one" }] },
            WriteReason.UserAction);

        service.Commit(
            service.Current with
            {
                App = service.Current.App with { Theme = "light" },
            },
            WriteReason.UserAction,
            "the theme");

        // A second screen is plugged in between the change and the undo.
        service.Commit(
            service.Current with
            {
                Monitors = [.. service.Current.Monitors, new MonitorConfig { StableId = "two" }],
            },
            WriteReason.TopologyReconcile);

        service.Undo().ShouldBeTrue();

        service.Current.App.Theme.ShouldBe("system");
        service.Current.Monitors.Select(m => m.StableId).ShouldBe(["one", "two"]);
    }

    [Fact]
    public void AnImportedFileLandsOnThisMachinesScreens()
    {
        string copy = Path.Combine(_dir, "copy.json");

        using (SettingsService theirs = Open())
        {
            theirs.Commit(
                theirs.Current with
                {
                    App = theirs.Current.App with { Theme = "light" },
                    Monitors =
                    [
                        new MonitorConfig
                        {
                            StableId = "their-first",
                            Widgets = [WidgetConfig.New("mcd.cpu")],
                            Edge = AppBarEdge.Left,
                        },
                        new MonitorConfig { StableId = "their-second" },
                    ],
                },
                WriteReason.UserAction);

            theirs.Export(copy);
        }

        File.Delete(Path.Combine(_dir, "config.json"));
        File.Delete(Path.Combine(_dir, "config.bak"));

        using SettingsService mine = Open();

        mine.Commit(
            mine.Current with
            {
                Monitors = [new MonitorConfig { StableId = "my-only", FriendlyName = "DELL" }],
            },
            WriteReason.UserAction);

        MonitorConfig before = mine.Current.Monitors[0];

        // One screen here, two in the file: the first arrangement lands, the
        // second has nowhere to go and is said so rather than dropped quietly.
        mine.Import(copy, "loaded").ShouldBe(1);

        mine.Current.App.Theme.ShouldBe("light");
        mine.Current.Monitors.Length.ShouldBe(1);
        mine.Current.Monitors[0].StableId.ShouldBe("my-only");
        mine.Current.Monitors[0].FriendlyName.ShouldBe("DELL");
        mine.Current.Monitors[0].Edge.ShouldBe(AppBarEdge.Left);
        mine.Current.Monitors[0].Widgets.Single().TypeId.ShouldBe("mcd.cpu");

        // And it is one press of undo away, like everything else a person does.
        mine.Undo().ShouldBeTrue();
        mine.Current.Monitors[0].ShouldBe(before);
    }

    [Fact]
    public void AFileThatIsNotSettingsIsRefused()
    {
        string junk = Path.Combine(_dir, "junk.json");
        File.WriteAllText(junk, "{ this is not json");

        using SettingsService service = Open();

        service.Import(junk, "loaded").ShouldBeNull();
    }

    [Fact]
    public void JsonThatIsNotOursIsNotTakenForSettings()
    {
        string other = Path.Combine(_dir, "other.json");
        File.WriteAllText(other, "{ \"name\": \"some other program\" }");

        using SettingsService service = Open();

        service.Import(other, "loaded").ShouldBeNull();
    }

    [Fact]
    public void HolesInTheFileAreTakenOutWhenItIsRead()
    {
        Write("""
            {
              "schemaVersion": 9,
              "app": { "presets": [null] },
              "monitors": [ null, { "stableId": "one", "widgets": [ null, { "instanceId": "a", "typeId": "mcd.clock" } ] } ]
            }
            """);

        using SettingsService service = Open();

        service.Current.Monitors.Single().Widgets.Single().InstanceId.ShouldBe("a");
        service.Current.App.Presets.ShouldBeEmpty();
    }

    [Fact]
    public void WhatThePowerPlanHadSurvivesARestartKeyForKey()
    {
        const string boost = "381b4222-f694-41f0-9685-ff5bb260df2e/be337238-0d82-4146-a960-4f3749d470c7/ac";
        var rule = new ProgramRule { Program = "game.exe", Cores = "p", Profile = CpuProfile.Max };

        using (SettingsService first = Open())
        {
            first.Commit(
                now => now with
                {
                    Processor = now.Processor with { Profile = CpuProfile.Quiet, Programs = [rule] },
                    PlanBefore = new PlanBackup
                    {
                        Machine = "THIS-PC",
                        Values = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
                            .Add(boost, "4")
                            .Add("mode", Guid.Empty.ToString("D")),
                    },
                },
                WriteReason.PowerPlan);

            first.Flush();
        }

        using SettingsService second = Open();

        // The keys come back exactly as written: the only record of what the
        // plan had is no use under a name nothing looks for.
        second.Current.PlanBefore.Machine.ShouldBe("THIS-PC");
        second.Current.PlanBefore.Values[boost].ShouldBe("4");
        second.Current.PlanBefore.Values["mode"].ShouldBe(Guid.Empty.ToString("D"));
        second.Current.Processor.Profile.ShouldBe(CpuProfile.Quiet);
        second.Current.Processor.Programs.Single().ShouldBe(rule);
    }

    [Fact]
    public void AWindowsChangeMadeBeforeARoundDoesNotPutTheOldRecordOfThePlanBack()
    {
        using SettingsService service = Open();
        SettingsModel seen = service.Current;

        // Written by a round of the processor's while the window was at it.
        var record = new PlanBackup
        {
            Machine = "THIS-PC",
            Values = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("a/b/ac", "4"),
        };
        service.Commit(now => now with { PlanBefore = record }, WriteReason.PowerPlan);

        service.Commit(seen with { App = seen.App with { Language = "uk-UA" } }, WriteReason.UserAction);

        service.Current.App.Language.ShouldBe("uk-UA");
        service.Current.PlanBefore.ShouldBe(record);
    }

    [Fact]
    public void AnImportLeavesTheRecordOfThisComputersPlanAlone()
    {
        string copy = Path.Combine(_dir, "copy.json");

        using SettingsService service = Open();
        service.Export(copy);

        // Quiet has been switched on since the copy was made.
        var record = new PlanBackup
        {
            Machine = "THIS-PC",
            Values = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("a/b/ac", "4"),
            HoldP = 3800,
        };
        service.Commit(now => now with { PlanBefore = record }, WriteReason.PowerPlan);

        service.Import(copy, "loaded").ShouldNotBeNull();

        service.Current.PlanBefore.ShouldBe(record);
    }

    [Fact]
    public void AFileFromTheVersionBeforeTheCeilingsIsReadWhole()
    {
        // 0.1.25 on a computer with Maximum in force and its turbo switched
        // off, and a program kept to its cores.
        Write("""
            {
              "schemaVersion": 10,
              "monitors": [],
              "processor": {
                "profile": "max",
                "onBattery": "max",
                "onMains": "max",
                "quiet": { "mode": "efficiency", "boost": 0, "maxP": 3000, "maxE": -1 },
                "max": { "mode": "performance", "boost": 0, "maxP": -1, "maxE": -1 },
                "programs": [ { "program": "game.exe", "cores": "p", "profile": "quiet" } ]
              },
              "planBefore": {
                "machine": "HOME",
                "values": {
                  "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c/be337238-0d82-4146-a960-4f3749d470c7/ac": "2",
                  "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c/be337238-0d82-4146-a960-4f3749d470c7/dc": "2",
                  "mode": "00000000-0000-0000-0000-000000000000"
                }
              }
            }
            """);

        using SettingsService service = Open();
        ProcessorSettings processor = service.Current.Processor;
        PlanBackup before = service.Current.PlanBefore;

        processor.Profile.ShouldBe(CpuProfile.Max);
        processor.OnBattery.ShouldBe(CpuProfile.Max);
        processor.OnMains.ShouldBe(CpuProfile.Max);
        processor.Quiet.ShouldBe(new CpuProfile { Mode = CpuProfile.Efficiency, Boost = 0, MaxP = 3000 });
        processor.Max.ShouldBe(new CpuProfile { Mode = CpuProfile.Performance, Boost = 0 });
        processor.Programs.ShouldBe([new ProgramRule { Program = "game.exe", Cores = "p", Profile = CpuProfile.Quiet }]);
        before.Machine.ShouldBe("HOME");
        before.Values.Count.ShouldBe(3);
        before.Values["8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c/be337238-0d82-4146-a960-4f3749d470c7/ac"].ShouldBe("2");

        // What it could not say yet.
        processor.HeatGuard.ShouldBeTrue();
        processor.Guarded.ShouldBeFalse();
        before.Wrote.ShouldBeEmpty();
        before.HoldP.ShouldBe(-1);
        before.HoldE.ShouldBe(-1);
        before.Told.ShouldBeFalse();
    }

    [Fact]
    public void UndoingAProfileLeavesTheRecordOfThePlanAlone()
    {
        using SettingsService service = Open();

        service.Commit(
            service.Current with { Processor = service.Current.Processor with { Profile = CpuProfile.Quiet } },
            WriteReason.UserAction,
            "switching the processor profile");

        // Written down by the profile going in: nobody's change to take back,
        // and the one thing that can put the plan back afterwards.
        service.Commit(
            now => now with
            {
                PlanBefore = new PlanBackup
                {
                    Machine = "THIS-PC",
                    Values = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("a/b/ac", "4"),
                },
            },
            WriteReason.PowerPlan);

        service.Undo().ShouldBeTrue();

        service.Current.Processor.Profile.ShouldBe(CpuProfile.Normal);
        service.Current.PlanBefore.Values["a/b/ac"].ShouldBe("4");
    }

    private SettingsService Open() => new(NullLogger<SettingsService>.Instance, _dir);

    private string Config() => File.ReadAllText(Path.Combine(_dir, "config.json"));

    private void Write(string content) =>
        File.WriteAllText(Path.Combine(_dir, "config.json"), content);
}
