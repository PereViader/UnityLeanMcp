using System;
using System.Collections.Generic;

namespace UnityEngine.UIElements
{
    public enum PickingMode
    {
        Position = 0,
        Ignore = 1
    }

    public interface IPanel
    {
        VisualElement visualTree { get; }
        VisualElement? Pick(Vector2 point);
        VisualElement? PickAll(Vector2 point, List<VisualElement> picked);
    }

    public class TestPanel : IPanel
    {
        public VisualElement visualTree { get; set; } = new VisualElement();
        public Func<Vector2, VisualElement?>? PickFunc { get; set; }
        public Action<Vector2, List<VisualElement>>? PickAllAction { get; set; }
        public bool ThrowOnPickAll { get; set; }
        public Vector2? LastPickPoint { get; private set; }

        public VisualElement? Pick(Vector2 point)
        {
            LastPickPoint = point;
            return PickFunc?.Invoke(point);
        }

        public VisualElement? PickAll(Vector2 point, List<VisualElement> picked)
        {
            LastPickPoint = point;
            if (ThrowOnPickAll)
            {
                throw new NotSupportedException("Simulated PickAll failure");
            }

            if (PickAllAction != null)
            {
                PickAllAction(point, picked);
                return picked.Count > 0 ? picked[0] : null;
            }

            return null;
        }
    }

    public static class RuntimePanelUtils
    {
        public static Func<IPanel, Vector2, Vector2>? ScreenToPanelFunc;

        public static Vector2 ScreenToPanel(IPanel panel, Vector2 screenPosition)
        {
            return ScreenToPanelFunc != null ? ScreenToPanelFunc(panel, screenPosition) : screenPosition;
        }
    }

    public class VisualElement
    {
        private readonly List<VisualElement> _children = new();
        private readonly List<string> _classes = new();

        public string name { get; set; } = string.Empty;
        public bool visible { get; set; } = true;
        public bool enabledSelf { get; set; } = true;
        public bool enabledInHierarchy { get; set; } = true;
        public bool focusable { get; set; } = false;
        public PickingMode pickingMode { get; set; } = PickingMode.Position;
        public IPanel? panel { get; set; }
        public VisualElement? parent { get; set; }
        public Rect layout { get; set; }
        public Rect worldBound { get; set; }

        public int childCount => _children.Count;
        public VisualElement this[int index] => _children[index];

        public void Add(VisualElement child)
        {
            child.parent = this;
            _children.Add(child);
        }

        public void AddToClassList(string className)
        {
            if (!_classes.Contains(className)) _classes.Add(className);
        }

        public IEnumerable<string> GetClasses() => _classes;
        public IEnumerable<VisualElement> Children() => _children;
    }

    public class TextElement : VisualElement
    {
        public string text { get; set; } = string.Empty;
    }

    public class Label : TextElement
    {
        public Label() { }
        public Label(string text) { this.text = text; }
    }

    public class Button : TextElement
    {
        public Button() { focusable = true; }
        public Button(Action? clickEvent) { focusable = true; }
    }

    public class PanelSettings : ScriptableObject
    {
        public float sortingOrder { get; set; }
    }

    public class UIDocument : Behaviour
    {
        public static readonly List<UIDocument> AllUIDocuments = new();

        public VisualElement? rootVisualElement { get; set; }
        public float sortingOrder { get; set; }
        public Object? visualTreeAsset { get; set; }
        public PanelSettings? panelSettings { get; set; }

        public UIDocument()
        {
            AllUIDocuments.Add(this);
        }
    }
}
