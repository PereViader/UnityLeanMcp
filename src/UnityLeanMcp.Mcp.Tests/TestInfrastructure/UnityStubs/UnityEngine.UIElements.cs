using System;
using System.Collections.Generic;

namespace UnityEngine.UIElements
{
    public class VisualElement
    {
        private readonly List<VisualElement> _children = new();
        private readonly List<string> _classes = new();

        public string name { get; set; } = string.Empty;
        public bool visible { get; set; } = true;
        public bool enabledSelf { get; set; } = true;
        public bool enabledInHierarchy { get; set; } = true;
        public Rect layout { get; set; }
        public Rect worldBound { get; set; }

        public int childCount => _children.Count;
        public VisualElement this[int index] => _children[index];

        public void Add(VisualElement child)
        {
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
        public Button() { }
        public Button(Action? clickEvent) { }
    }

    public class UIDocument : Behaviour
    {
        public static readonly List<UIDocument> AllUIDocuments = new();

        public VisualElement? rootVisualElement { get; set; }
        public float sortingOrder { get; set; }
        public Object? visualTreeAsset { get; set; }
        public Object? panelSettings { get; set; }

        public UIDocument()
        {
            AllUIDocuments.Add(this);
        }
    }
}
