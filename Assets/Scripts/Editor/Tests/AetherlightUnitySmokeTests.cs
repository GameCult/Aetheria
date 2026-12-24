using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Aetheria.Aetherlight.Editor.Tests
{
    public sealed class AetherlightUnitySmokeTests
    {
        private static readonly string[] ExpectedExports =
        {
            "al_abi_version",
            "al_free_buffer",
            "al_free_world",
            "al_create",
            "al_open",
            "al_submit",
            "al_export",
            "al_query",
        };

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpLibFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr hModule);

        private static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        [Test]
        public void PluginLoadAndExportsAndImporterMeta()
        {
            PlayerStaging.Validate(ProjectRoot, "win64");

            var importer = AssetImporter.GetAtPath("Assets/Plugins/x86_64/aetherlight.dll") as PluginImporter;
            Assert.IsNotNull(importer, "Expected PluginImporter at Assets/Plugins/x86_64/aetherlight.dll.");
            Assert.IsFalse(importer.GetCompatibleWithAnyPlatform(), "PluginImporter AnyPlatform must be disabled.");
            Assert.IsTrue(importer.GetCompatibleWithEditor(), "PluginImporter Editor must be enabled.");
            Assert.AreEqual("Windows", importer.GetEditorData("OS"));
            Assert.AreEqual("x86_64", importer.GetEditorData("CPU"));
            Assert.IsTrue(importer.GetCompatibleWithPlatform(BuildTarget.StandaloneWindows64), "PluginImporter StandaloneWindows64 must be enabled.");
            Assert.AreEqual("x86_64", importer.GetPlatformData(BuildTarget.StandaloneWindows64, "CPU"));

            string dllPath = Path.Combine(Application.dataPath, "Plugins", "x86_64", "aetherlight.dll");
            IntPtr module = LoadLibraryW(dllPath);
            Assert.AreNotEqual(IntPtr.Zero, module, $"LoadLibraryW failed for {dllPath} (error={Marshal.GetLastWin32Error()}).");
            try
            {
                foreach (string export in ExpectedExports)
                {
                    IntPtr proc = GetProcAddress(module, export);
                    Assert.AreNotEqual(IntPtr.Zero, proc, $"Missing native export '{export}' in aetherlight.dll.");
                }
            }
            finally
            {
                FreeLibrary(module);
            }

            Assert.AreEqual(1u, AetherlightSystemBridge.AbiVersion());
        }

        [Test]
        public void LiveWorldCommitDeltaSifterAndRoundtrip()
        {
            var w = CreateBlownCoverWorld();
            using (w.Bridge)
            {
                ulong rev = 0;
                var repKey = new ImportKey("aetheria.reputation", $"{w.Victim.Value:D}/dis/blown-unity");
                w.Bridge.Submit(
                    rev++,
                    NarrativeCommand.DeclareFactsBatch(new[]
                    {
                        new FactBatchItem(
                            "Compromised Cover",
                            new Statement("Agent slipped clearance code."),
                            FactBatchStanding.Claimed(w.Victim),
                            Confidence.Believed,
                            key: FactKey.Reputation(w.Victim, ReputationAspect.Discretion, "blown-unity"),
                            deliverTo: new[] { w.Leaker, w.Bystander, w.Victim }),
                    }));
                var factTarget = w.Bridge.LookupImportKey(repKey).Found as ImportKeyTarget.FactTarget;
                Assert.IsNotNull(factTarget);

                w.Bridge.Submit(rev++, NarrativeCommand.CommunicateFact(w.Leaker, factTarget.Id, Audience.Colocated));
                w.Bridge.Submit(rev++, NarrativeCommand.ReleaseDependency(w.Victim, DependencyTarget.Route(w.Route)));
                w.Bridge.Submit(rev++, NarrativeCommand.VacateOffice(w.Employer, new OfficeName("harbor_master")));
                w.Bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(w.Leaker), w.Victim, 2));

                var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
                sifter.Drain(w.Bridge);

                Assert.AreEqual(1u, sifter.PatternCounts[StarterPatternIds.BlownCoverCareerRuin]);
                DetectedArc arc = sifter.GetRankedThreads().Single(a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin);
                Assert.AreEqual(5, arc.Specificity);
                Assert.AreEqual(2450u, arc.SalienceStu);

                Assert.IsFalse(arc.IsObservableBy(w.Bridge.Observer, w.Bystander, Confidence.Doubted));
                Assert.IsTrue(arc.IsObservableBy(w.Bridge.Observer, w.Victim, Confidence.Believed));
                Assert.IsTrue(arc.IsObservableBy(w.Bridge.Observer, w.Employer, Confidence.Believed));
                Assert.IsFalse(sifter.GetObservableThreads(w.Bridge.Observer, w.Bystander, Confidence.Doubted)
                    .Any(a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin));
                Assert.IsTrue(sifter.GetObservableThreads(w.Bridge.Observer, w.Victim, Confidence.Believed)
                    .Any(a => a.ThreadId == arc.ThreadId));
                Assert.IsTrue(sifter.GetObservableThreads(w.Bridge.Observer, w.Employer, Confidence.Believed)
                    .Any(a => a.ThreadId == arc.ThreadId));

                HeadSnapshot liveHead = w.Bridge.Observer.GetHead();
                byte[] journal = w.Bridge.Export();
                using (var reopened = AetherlightSystemBridge.Open(journal, new OpenMeta(), out HeadSnapshot openedHead))
                {
                    Assert.AreEqual(liveHead.WorldId, openedHead.WorldId);
                    Assert.AreEqual(liveHead.Revision, openedHead.Revision);
                    Assert.AreEqual(liveHead.StateDigest, openedHead.StateDigest);

                    HeadSnapshot queriedHead = reopened.Observer.GetHead();
                    Assert.AreEqual(liveHead.WorldId, queriedHead.WorldId);
                    Assert.AreEqual(liveHead.Revision, queriedHead.Revision);
                    Assert.AreEqual(liveHead.StateDigest, queriedHead.StateDigest);
                }
            }
        }

        [Test]
        public void DisposeLifecycleAndRepeatedCreateDispose()
        {
            var genesis = new GenesisRequest(
                new PrincipalId("smoke@example.test"),
                "Lifecycle World",
                declarations: new[]
                {
                    GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("lc-station")),
                    GenesisDeclaration.Subject(
                        new DraftHandle("actor"),
                        "Actor",
                        SubjectKind.Person,
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: new ImportKey("aetheria.npc", "lc-actor")),
                });

            AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
            bridge.Dispose();
            bridge.Dispose();

            Assert.Throws<ObjectDisposedException>(() => bridge.Observer.GetHead());
            Assert.Throws<ObjectDisposedException>(() => bridge.PullDeltas(0, 1));
            Assert.Throws<ObjectDisposedException>(() => bridge.Export());
            Assert.Throws<ObjectDisposedException>(() => bridge.Submit(0, NarrativeCommand.AdvanceTime(1)));

            for (int i = 0; i < 64; i++)
            {
                using (var iter = AetherlightSystemBridge.Create(genesis, out _))
                {
                    iter.Submit(0, NarrativeCommand.AdvanceTime(1));
                    var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
                    sifter.Drain(iter);
                    Assert.AreEqual(1UL, iter.Observer.GetHead().Revision);
                }
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        private static (
            AetherlightSystemBridge Bridge,
            SubjectId Employer,
            SubjectId Victim,
            SubjectId Leaker,
            SubjectId Bystander,
            EdgeId Route)
            CreateBlownCoverWorld()
        {
            var stationKey = new ImportKey("aetheria.installation", "unity-bc-station");
            var employerKey = new ImportKey("aetheria.inst", "unity-bc-employer");
            var victimKey = new ImportKey("aetheria.npc", "unity-bc-victim");
            var leakerKey = new ImportKey("aetheria.npc", "unity-bc-leaker");
            var bystanderKey = new ImportKey("aetheria.npc", "unity-bc-bystander");

            var genesis = new GenesisRequest(
                new PrincipalId("owner@example.test"),
                "Unity BlownCover Smoke World",
                declarations: new[]
                {
                    GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("unity-bc-station")),
                    GenesisDeclaration.Place(
                        new DraftHandle("bay"),
                        "Bay",
                        container: Ref<EntityId>.Draft(new DraftHandle("station"))),
                    GenesisDeclaration.Route(
                        new DraftHandle("dock_route"),
                        "Dock Route",
                        Ref<EntityId>.Draft(new DraftHandle("station")),
                        Ref<EntityId>.Draft(new DraftHandle("bay")),
                        AccessKind.Public,
                        1),
                    GenesisDeclaration.Subject(
                        new DraftHandle("employer"),
                        "Guild Employer",
                        SubjectKind.Institution,
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: employerKey),
                    GenesisDeclaration.Subject(
                        new DraftHandle("victim"),
                        "Agent Victim",
                        SubjectKind.Person,
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: victimKey),
                    GenesisDeclaration.Subject(
                        new DraftHandle("leaker"),
                        "Leaker",
                        SubjectKind.Person,
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: leakerKey),
                    GenesisDeclaration.Subject(
                        new DraftHandle("bystander"),
                        "Bystander",
                        SubjectKind.Person,
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: bystanderKey),
                },
                operations: new[]
                {
                    GenesisOp.OpenOffice(
                        Ref<SubjectId>.Draft(new DraftHandle("employer")),
                        new OfficeName("harbor_master"),
                        new[] { new AuthorityKindName("harbor_control") }),
                    GenesisOp.InstallIncumbent(
                        Ref<SubjectId>.Draft(new DraftHandle("employer")),
                        new OfficeName("harbor_master"),
                        Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                    GenesisOp.Bind(
                        Ref<SubjectId>.Draft(new DraftHandle("victim")),
                        GenesisDependencyTarget.Route(Ref<EdgeId>.Draft(new DraftHandle("dock_route")))),
                });

            AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
            DeltaBatch rev0 = bridge.PullDeltas(0, 1);
            var created = rev0.Commits[0].Effect as CommitEffect.WorldCreatedEffect;
            Assert.IsNotNull(created);
            EdgeId route = created.Resolved.Routes.Single().EdgeId;

            SubjectId employer = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(employerKey).Found).Id;
            SubjectId victim = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(victimKey).Found).Id;
            SubjectId leaker = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(leakerKey).Found).Id;
            SubjectId bystander = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;

            return (bridge, employer, victim, leaker, bystander, route);
        }
    }
}
