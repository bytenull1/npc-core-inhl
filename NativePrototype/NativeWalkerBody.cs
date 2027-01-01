using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPC.Core.NativePrototype;

/// <summary>Creates an inactive walker with the game's serialized capsule and no player scripts.</summary>
public static class NativeWalkerBody
{
    public static CharacterController Create(GameManager game, string name, Vector3 position,
        Quaternion rotation, bool keepModel, out Animator? animator)
    {
        var prefab = game.playerPrefab;
        if (prefab == null) throw new InvalidOperationException("The player prefab is unavailable.");

        var staging = new GameObject("NPC body staging");
        staging.SetActive(false);
        GameObject? clone = null;
        try
        {
            clone = Object.Instantiate(prefab.gameObject, staging.transform);
            clone.name = name;
            clone.SetActive(false);

            animator = clone.GetComponent<PlayerController>().animator;
            foreach (MonoBehaviour component in clone.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (component != null) Object.DestroyImmediate(component);
            }
            foreach (Camera camera in clone.GetComponentsInChildren<Camera>(true)) camera.enabled = false;
            foreach (Light light in clone.GetComponentsInChildren<Light>(true)) light.enabled = false;
            foreach (Rigidbody rigidbody in clone.GetComponentsInChildren<Rigidbody>(true)) rigidbody.isKinematic = true;

            CharacterController controller = clone.GetComponent<CharacterController>();
            if (controller == null) throw new InvalidOperationException("The walker has no character controller.");
            foreach (Collider collider in clone.GetComponentsInChildren<Collider>(true))
            {
                if (collider != controller) collider.enabled = false;
            }

            foreach (Renderer renderer in clone.GetComponentsInChildren<Renderer>(true))
            {
                if (!keepModel)
                {
                    renderer.enabled = false;
                }
                else if (renderer is SkinnedMeshRenderer mesh)
                {
                    mesh.gameObject.layer = 0;
                    if (!mesh.gameObject.activeInHierarchy && mesh.transform.parent.gameObject.activeSelf)
                        mesh.gameObject.SetActive(true);
                    mesh.enabled = mesh.name != "Avatar";
                }
            }
            if (!keepModel && animator != null) animator.enabled = false;

            clone.transform.SetParent(game.WorldAnchor, false);
            clone.transform.SetPositionAndRotation(position, rotation);
            return controller;
        }
        catch
        {
            if (clone != null) Object.Destroy(clone);
            throw;
        }
        finally
        {
            Object.Destroy(staging);
        }
    }
}
