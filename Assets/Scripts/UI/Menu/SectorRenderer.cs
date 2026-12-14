using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UniRx;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using CultMath;
using CultMath.UnityBridge;
using static CultMath.math;
using float2 = CultMath.float2;

public class SectorRenderer : MonoBehaviour, IBeginDragHandler, IDragHandler, IScrollHandler
{
    public ClickRaycaster Raycaster;
    public PropertiesPanel Properties;
    public Canvas Canvas;
    public SectorMap Map;
    public ActionGameManager GameManager;
    public Camera SectorCamera;
    public MeshRenderer SectorBackgroundRenderer;
    public float ZoomSpeed;
    public float MinViewSize = .1f;
    public float MaxViewSize = 2;
    // public float PathAnimationDamping = .01f;
    // public float PathAnimationDuration = 30;
    // public float PathAnimationDurationPadding = 1.1f;
    public GameObject LegendPanel;
    public float LinkAnimationDuration;
    public float IconAnimationDuration;

    private float2 _startMousePosition;
    private float2 _startMapPosition;

    private Transform _sectorBackgroundTransform;
    private Transform _sectorCameraTransform;
    private Image _outputImage;
    private RenderTexture _outputTexture;
    private int2 _size;
    private bool _init;
    private float _aspectRatio;
    private float _sectorBackgroundDepth;
    private float _sectorCameraDepth;
    
    private float2 _position = float2(0.5f);
    private float _viewSize = .5f;
    
    void Start()
    {
        _outputImage = GetComponent<Image>();
        _sectorBackgroundTransform = SectorBackgroundRenderer.transform;
        _sectorBackgroundDepth = _sectorBackgroundTransform.position.z;
        _sectorCameraTransform = SectorCamera.transform;
        _sectorCameraDepth = _sectorCameraTransform.position.z;
        Raycaster.OnClickMiss += data =>
        {
            Properties.gameObject.SetActive(false);
        };
        Map.ZoneClicked.Subscribe(zone =>
        {
            SfxHooks.EmitUi(SfxCue.SectorZoneSelect);
            Properties.gameObject.SetActive(true);
            Properties.Clear();
            Properties.Title.text = zone.Name;
            Properties.AddProperty("Owner", () => zone.Owner?.Name ?? "None");
            var otherFactions = zone.Factions
                .Where(f => f != zone.Owner)
                .Select(f=>f.Name).ToArray();
            if (otherFactions.Length > 0)
                Properties.AddProperty("Factions Present", () => string.Join(", ", otherFactions));
            var density = saturate(ActionGameManager.CurrentGalaxy.Background.CloudDensity(zone.Position)/2);
            var radius = GameManager.Settings.ZoneSettings.ZoneRadius.Evaluate(density);
            var mass = GameManager.Settings.ZoneSettings.ZoneMass.Evaluate(density);
            Properties.AddProperty("Mass", () => ActionGameManager.PlayerSettings.Format(mass));
            Properties.AddProperty("Radius", () => ActionGameManager.PlayerSettings.Format(radius));
            // The map shows the zone the player is in live and every other zone as he last saw it (RegionClock.Seen).
            var seen = RegionClock.Seen(zone, GameManager.Zone);
            if (seen == null)
            {
                Properties.AddProperty(() => "Has not been visited");
                return;
            }
            string Count(System.Func<BodyData, bool> where) => seen.Planets.Select(body => ActionGameManager.CultCache.Get(body)).Count(where).ToString();
            string Hulls(HullType type) => seen.Entities
                .Count(entity => ((HullData) GameManager.ItemManager.GetData(entity.Hull)).HullType == type).ToString();
            var planetCount = Count(body => body is PlanetData);
            Properties.AddProperty("Planets", () => planetCount);
            var beltCount = Count(body => body is AsteroidBeltData);
            Properties.AddProperty("Asteroid Belts", () => beltCount);
            var giantCount = Count(body => body is GasGiantData && !(body is SunData));
            Properties.AddProperty("Gas Giants", () => giantCount);
            var starCount = Count(body => body is SunData);
            Properties.AddProperty("Stars", () => starCount);
            var stationCount = Hulls(HullType.Station);
            Properties.AddProperty("Stations", () => stationCount);
            var turretCount = Hulls(HullType.Turret);
            Properties.AddProperty("Turrets", () => turretCount);
            var shipCount = Hulls(HullType.Ship);
            Properties.AddProperty("Ships", () => shipCount);
            if (zone.Contents != GameManager.Zone)
            {
                var age = System.TimeSpan.FromSeconds(System.Math.Max(0, GameManager.Zone.ExactTime - seen.Time));
                var ago = age.TotalMinutes < 1 ? $"{age.Seconds} s" : age.TotalHours < 1 ? $"{age.Minutes} min" : $"{(int) age.TotalHours} h {age.Minutes} min";
                Properties.AddProperty("Last seen", () => $"{ago} ago");
            }
        });
    }
    
    private void OnEnable()
    {
        _init = true;
        SectorCamera.gameObject.SetActive(true);
        _position = GameManager.Zone.GalaxyZone.Position;
        _viewSize = .25f;
        
        Map.StartReveal(LinkAnimationDuration, IconAnimationDuration);
        Map.MarkPlayerLocation(GameManager.CurrentEntity.Zone.GalaxyZone);
    }

    private void OnDisable()
    {
        if (_outputTexture != null)
        {
            _outputTexture.Release();
            _outputTexture = null;
        }
        SectorCamera.gameObject.SetActive(false);
    }

    void LateUpdate()
    {
        var size = int2(Screen.width, Screen.height);
        if (_init || size.x != _size.x || size.y != _size.y)
        {
            _aspectRatio = (float) size.x / size.y;
            _size = size;
            if (_outputTexture != null)
            {
                _outputTexture.Release();
            }
            _outputTexture = new RenderTexture(_size.x, _size.y, 0, RenderTextureFormat.Default);
            SectorCamera.targetTexture = _outputTexture;
            _outputImage.material.SetTexture("_DetailTex", _outputTexture);
        }

        UpdateCamera();
    }

    void UpdateCamera()
    {
        var halfSize = _viewSize / 2;
        var bounds = float4(
            _position.x - _aspectRatio * halfSize, 
            _position.y - halfSize, 
            _position.x + _aspectRatio * halfSize, 
            _position.y + halfSize);
        _sectorBackgroundTransform.position = new Vector3(_position.x, _position.y, _sectorBackgroundDepth);
        _sectorBackgroundTransform.localScale = new Vector3(_aspectRatio * _viewSize, _viewSize);
        _sectorCameraTransform.position = new Vector3(_position.x, _position.y, _sectorCameraDepth);
        SectorCamera.orthographicSize = halfSize;
        SectorBackgroundRenderer.material.SetVector("Extents", bounds.ToUnity());
    }

    public void OnBeginDrag(PointerEventData eventData)
    {
        _startMousePosition = eventData.position.ToCultMath();
        _startMapPosition = _position;
    }

    public void OnDrag(PointerEventData eventData)
    {
        _position = _startMapPosition - (eventData.position.ToCultMath() - _startMousePosition) / _size.y * _viewSize;
    }

    public void OnScroll(PointerEventData eventData)
    {
        var mapCenter = float2((float)Screen.width / 2, (float)Screen.height / 2);
        var oldPointerPosition = _position + (eventData.position.ToCultMath() - mapCenter) / Screen.height * _viewSize;
        _viewSize = clamp(_viewSize * (1 - eventData.scrollDelta.y * ZoomSpeed), MinViewSize, MaxViewSize);
        var pointerPosition = _position + (eventData.position.ToCultMath() - mapCenter) / Screen.height * _viewSize;
        _position += oldPointerPosition - pointerPosition;
    }
}
