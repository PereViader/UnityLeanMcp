using System;
using System.Collections.Generic;

namespace UnityEngine.EventSystems
{
    public interface IPointerClickHandler { }

    public class EventSystem : MonoBehaviour
    {
        public static EventSystem? current { get; set; }
    }

    public class PointerEventData
    {
        public EventSystem? eventSystem { get; }
        public Vector2 position { get; set; }

        public PointerEventData(EventSystem? eventSystem)
        {
            this.eventSystem = eventSystem;
        }
    }

    public struct RaycastResult
    {
        public GameObject? gameObject { get; set; }
        public Component? module;
        public float distance;
        public float index;
        public int depth;
        public int sortingLayer;
        public int sortingOrder;
        public Vector2 screenPosition;
    }
}

namespace UnityEngine.UI
{
    public class Graphic : MonoBehaviour
    {
        public virtual Material? material { get; set; }
        public virtual Material? defaultMaterial { get; set; }
        public bool raycastTarget { get; set; } = true;
    }

    public class MaskableGraphic : Graphic { }

    public class Image : MaskableGraphic { }

    public class Text : MaskableGraphic
    {
        public string text { get; set; } = string.Empty;
    }

    public class Selectable : MonoBehaviour
    {
        public bool interactable { get; set; } = true;
    }

    public class Button : Selectable, UnityEngine.EventSystems.IPointerClickHandler { }

    public class GraphicRaycaster : Behaviour
    {
        public static Action<GraphicRaycaster, UnityEngine.EventSystems.PointerEventData, List<UnityEngine.EventSystems.RaycastResult>>? RaycastAction;

        public virtual Camera? eventCamera { get; set; }
        public virtual int sortOrderPriority { get; set; } = int.MinValue;
        public virtual int renderOrderPriority { get; set; } = int.MinValue;
        public virtual GraphicRaycaster? rootRaycaster { get; set; }

        public void Raycast(UnityEngine.EventSystems.PointerEventData eventData, List<UnityEngine.EventSystems.RaycastResult> resultAppendList)
        {
            RaycastAction?.Invoke(this, eventData, resultAppendList);
        }
    }
}
