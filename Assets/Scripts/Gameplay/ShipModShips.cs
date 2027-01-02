using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GameCult.Caching;
using UnityEngine;
using Object = UnityEngine.Object;

// Mod ships in the running game. Compose (Bind) is the one verdict on whether a mod hull exists, from the package's files;
// Preload only builds a prototype for each, keyed by the hull's record key, into an inactive assembled copy that Instantiate
// clones synchronously, so LoadEntity never loads async. ImportFault reports what the Unity importer made of a composed hull:
// a composed hull Preload cannot build is an import fault: Loading faults with ImportFault, naming every such hull's package.
// The prototypes are cache-only: rebuilt every boot from the catalog, the mod GLBs and the template.
public static class ShipModShips
{
    // Thrown by Loading when composed hulls could not be imported. It names the packages and changes no catalog.
    public sealed class ImportFault : Exception
    {
        public ShipModCatalog.Exclusion[] Faults { get; }

        public ImportFault(ShipModCatalog.Exclusion[] faults) :
            base("Mod ships the game could not import: " + string.Join("; ", faults.Select(fault => fault.ToString())))
        {
            Faults = faults;
        }
    }

    private static readonly Dictionary<CultRecordKey, GameObject> Prototypes = new Dictionary<CultRecordKey, GameObject>();
    private static readonly List<ShipModVisual.Instance> LoadedVisuals = new List<ShipModVisual.Instance>();
    private static GameObject _prototypeRoot;
    private static CultCache _catalog;

    // Set by Preload; complete when every hull has its prototype, and faulted when any could not be built (ImportFault)
    // or the preload itself cannot run.
    public static Task Loading { get; private set; } = Task.CompletedTask;

    public static Task Preload(CultCache catalog, string modsRoot)
    {
        Loading = PreloadAsync(catalog, modsRoot);
        Loading.ContinueWith(task => Debug.LogException(task.Exception), TaskContinuationOptions.OnlyOnFaulted);
        return Loading;
    }

    private static async Task PreloadAsync(CultCache catalog, string modsRoot)
    {
        foreach (var loaded in LoadedVisuals) loaded.Destroy();
        LoadedVisuals.Clear();
        if (_prototypeRoot != null)
        {
            if (Application.isPlaying) Object.Destroy(_prototypeRoot);
            else Object.DestroyImmediate(_prototypeRoot);
            _prototypeRoot = null;
        }
        Prototypes.Clear();
        _catalog = catalog;
        var hulls = catalog.GetAll<HullData>().Where(hull => hull.Visual.IsSet()).ToArray();
        if (hulls.Length == 0) return;
        var template = EngineAssets.Load<ShipModTemplate>(ShipModTemplate.Key);
        if (template == null)
            throw new InvalidOperationException($"The ship mod template prefab ({ShipModTemplate.Key}) is not loadable.");
        var root = new GameObject("Mod Ship Prototypes");
        root.SetActive(false);
        _prototypeRoot = root;
        // DontDestroyOnLoad is play-mode only; the edit-mode play smoke builds the same prototypes
        // without it, and nothing there loads scenes.
        if (Application.isPlaying) Object.DontDestroyOnLoad(root);
        var faults = new List<ShipModCatalog.Exclusion>();
        foreach (var hull in hulls)
        {
            ShipModVisual.Instance visual = null;
            try
            {
                var package = ShipModCatalog.PackageOf(catalog, hull, modsRoot);
                visual = await ShipModVisual.LoadAsync(package, root.transform);
                visual.Root.SetActive(false);
                Assemble(visual, package.Hull, package.Visual, template);
                LoadedVisuals.Add(visual);
                Prototypes[catalog.RefOf(hull).Key] = visual.Root;
            }
            catch (Exception error)
            {
                visual?.Destroy();
                faults.Add(new ShipModCatalog.Exclusion { Package = catalog.Get(hull.Visual)?.Id ?? "(all mods)", Reason = $"{hull.Name}: {error.Message}" });
            }
        }
        if (faults.Count > 0) throw new ImportFault(faults.ToArray());
    }

    // A live ship body for a mod hull. Refuses loudly when the prototype is missing: nothing is loaded here.
    public static GameObject Instantiate(HullData hull, Transform parent)
    {
        if (!Loading.IsCompletedSuccessfully)
            throw new InvalidOperationException($"{hull.Name}: mod ships are not preloaded ({Loading.Status}).");
        if (!Prototypes.TryGetValue(_catalog.RefOf(hull).Key, out var prototype))
            throw new InvalidOperationException($"{hull.Name}: no mod ship prototype for this hull.");
        var body = Object.Instantiate(prototype, parent, false);
        body.SetActive(true);
        return body;
    }

    // Fills an instance on the visual's root from its anchors, as ShipModPlan says; the shared effects come from the
    // template. Nothing here decides a slot: the plan does. The schematic lines stay in the prototype but are hidden in
    // world; the in-world ship is the GLB. A Ship hull gets a ShipInstance and a tractor beam; any other hull (a station)
    // gets a plain EntityInstance, because ShipInstance flies (SetEntity and Update read its thrusters) and a station does not.
    public static EntityInstance Assemble(ShipModVisual.Instance visual, HullData hull, ShipAuthoring ship, ShipModTemplate template)
    {
        var plan = ShipModPlan.Build(hull, ship);
        var minimap = LayerMask.NameToLayer("Minimap");
        var combat = LayerMask.NameToLayer("Combat");
        if (minimap < 0 || combat < 0) throw new InvalidOperationException("Minimap or Combat layer is missing");

        // The name a catalog hardpoint matches at runtime is its anchor id.
        Transform Node(string id)
        {
            var node = visual.Anchors[id];
            node.name = id;
            return node;
        }
        // An importer report, not a verdict: Bind has already judged the file.
        MeshRenderer Renderer(string id)
        {
            var found = Node(id).GetComponentInChildren<MeshRenderer>(true);
            if (found == null) throw new InvalidOperationException($"{ship.Id}: anchor {id} needs a mesh in its GLB node.");
            return found;
        }

        var mapIcon = Renderer(plan.MapIcon);
        mapIcon.sharedMaterial = template.MapIcon;
        mapIcon.gameObject.layer = minimap;

        var hullNode = Node(plan.HullCollider);
        var hullFilter = hullNode.GetComponent<MeshFilter>();
        var hullMesh = hullFilter != null ? hullFilter.sharedMesh : null;
        if (hullMesh == null)
            throw new InvalidOperationException($"{ship.Id}: hull-collider anchor {plan.HullCollider} needs a mesh in its GLB node.");
        if (!hullMesh.isReadable)
            throw new InvalidOperationException($"{ship.Id}: the hull-collider mesh imported unreadable, so it cannot back a MeshCollider.");
        hullNode.gameObject.layer = combat;
        // The collision hull is never drawn. Its renderer takes the invisible material, which is serialized and so survives
        // the prototype's clone; forceRenderingOff would not survive Instantiate.
        var hullRenderer = hullNode.GetComponent<MeshRenderer>();
        if (hullRenderer != null) Hide(hullRenderer, template.Invisible);
        var collider = AddOrGet<MeshCollider>(hullNode.gameObject);
        collider.sharedMesh = hullMesh;
        collider.convex = true;
        var surface = AddOrGet<HullCollider>(hullNode.gameObject);

        var shieldMarker = Node(plan.Shield);
        var shield = Object.Instantiate(template.Shield.GetComponent<ShieldManager>(), shieldMarker, false);
        Reset(shield.transform);
        AddOrGet<ShieldEnvelope>(shield.gameObject);
        var isShip = hull.HullType == HullType.Ship;
        // The tractor anchor stays required by the plan; a station leaves it unused.
        TractorBeam tractor = null;
        if (isShip)
        {
            tractor = Object.Instantiate(template.TractorBeam.GetComponent<TractorBeam>(), Node(plan.Tractor), false);
            Reset(tractor.transform);
        }

        var thrusters = plan.Thrusters.Select(id =>
        {
            // The thruster's mesh is its exhaust's emission surface, never drawn (ruling thrusters-radiators-are-meshes).
            // The invisible material is serialized, so it survives the prototype's clone, and EntityInstance keeps it as
            // this renderer's visible material; forceRenderingOff would not survive Instantiate.
            var hardpoint = AddOrGet<ThrusterHardpoint>(Node(id).gameObject);
            hardpoint.Emitter = Renderer(id);
            Hide(hardpoint.Emitter, template.Invisible);
            return hardpoint;
        }).ToArray();
        var radiators = plan.Radiators.Select(id =>
        {
            var hardpoint = AddOrGet<RadiatorHardpoint>(Node(id).gameObject);
            hardpoint.Mesh = Renderer(id);
            return hardpoint;
        }).ToArray();
        var weapons = plan.Weapons.Select(weapon =>
        {
            var hardpoint = AddOrGet<WeaponHardpoint>(Node(weapon.Mount).gameObject);
            hardpoint.FiringPoint = weapon.Muzzles.Select(Node).ToArray();
            return hardpoint;
        }).ToArray();

        void HideSchematicBox(Transform box)
        {
            if (box == null) return;
            foreach (var r in box.GetComponentsInChildren<Renderer>(true))
                Hide(r, template.Invisible);
        }
        void HideDirectSchematicBoxChildren(Transform parent)
        {
            if (parent == null) return;
            for (var i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                if (child.name.StartsWith("schematic:", StringComparison.Ordinal))
                    HideSchematicBox(child);
            }
        }

        HideDirectSchematicBoxChildren(hullNode);
        if (plan.Parts != null)
        {
            foreach (var part in plan.Parts)
                HideDirectSchematicBoxChildren(Node(part.Id));
        }
        if (plan.SchematicBoxes != null)
        {
            foreach (var boxId in plan.SchematicBoxes)
                HideSchematicBox(Node(boxId));
        }
        if (visual.SchematicBoxes != null)
        {
            foreach (var box in visual.SchematicBoxes)
                HideSchematicBox(box);
        }

        var lines = visual.Root.transform.Find("Schematic Lines");
        if (lines != null) lines.gameObject.SetActive(false);

        EntityInstance instance = isShip ? AddOrGet<ShipInstance>(visual.Root) : AddOrGet<EntityInstance>(visual.Root);
        instance.MapIcon = mapIcon;
        instance.InfluencePrefab = null;
        instance.PingPrefab = template.Ping.transform;
        instance.InvisibleMaterial = template.Invisible;
        instance.Shield = shield;
        instance.HullColliders = new[] { surface };
        instance.ThrusterHardpoints = thrusters;
        instance.WeaponHardpoints = weapons;
        instance.RadiatorHardpoints = radiators;
        if (plan.Joints != null && plan.Joints.Length > 0)
        {
            var rigBinder = AddOrGet<RigJointBinder>(visual.Root);
            rigBinder.Configure(plan.Joints, visual.Joints);
            instance.RigJointBinder = rigBinder;
        }
        instance.DestroyEffect = template.DestroyEffect;
        if (instance is ShipInstance flier) flier.TractorBeam = tractor;
        return instance;
    }

    // Every material slot takes the invisible material, so the renderer draws nothing on the prototype and on every clone.
    public static void Hide(Renderer renderer, Material invisible) =>
        renderer.sharedMaterials = Enumerable.Repeat(invisible, renderer.sharedMaterials.Length).ToArray();

    private static void Reset(Transform transform)
    {
        transform.localPosition = Vector3.zero;
        transform.localRotation = Quaternion.identity;
    }

    private static T AddOrGet<T>(GameObject gameObject) where T : Component =>
        gameObject.TryGetComponent<T>(out var found) ? found : gameObject.AddComponent<T>();
}
