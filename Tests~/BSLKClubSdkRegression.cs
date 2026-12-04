using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using BSLK.Optimizer;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

public static class BSLKClubSdkRegression
{
    public static void Run()
    {
        try
        {
            string fixture = "Assets/SdkTest_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(fixture));
            var root = new GameObject("SdkAvatar");
            var descriptor = root.AddComponent<VRCAvatarDescriptor>();
            Type pipelineType = FindType("VRC.Core.PipelineManager");
            Component pipeline = root.GetComponent(pipelineType) ?? root.AddComponent(pipelineType);
            pipelineType.GetField("blueprintId").SetValue(pipeline, "avtr_00000000-0000-0000-0000-000000000000");
            var wardrobe = new GameObject("Shirt"); wardrobe.transform.SetParent(root.transform);
            var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 } };
            wardrobe.AddComponent<MeshFilter>().sharedMesh = mesh;
            wardrobe.AddComponent<MeshRenderer>().sharedMaterial = new Material(Shader.Find("Standard"));
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Shirt", typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1, 0));
            AssetDatabase.CreateAsset(clip, fixture + "/clothes.anim");
            var controller = AnimatorController.CreateAnimatorControllerAtPath(fixture + "/Clothes.controller");
            controller.AddParameter("Clothes", AnimatorControllerParameterType.Bool);
            controller.AddLayer("Outfit");
            var state = controller.layers[1].stateMachine.AddState("Clothing"); state.motion = clip;
            controller.layers[1].stateMachine.AddAnyStateTransition(state).AddCondition(AnimatorConditionMode.If, 0, "Clothes");
            root.AddComponent<Animator>().runtimeAnimatorController = controller;
            // Layers as the SDK inspector initializes them; build plugins such as VRCFury require them.
            Func<VRCAvatarDescriptor.AnimLayerType, VRCAvatarDescriptor.CustomAnimLayer> layer = type => new VRCAvatarDescriptor.CustomAnimLayer { type = type, isDefault = true };
            descriptor.customizeAnimationLayers = true;
            descriptor.baseAnimationLayers = new[] { layer(VRCAvatarDescriptor.AnimLayerType.Base), layer(VRCAvatarDescriptor.AnimLayerType.Additive),
                layer(VRCAvatarDescriptor.AnimLayerType.Gesture), layer(VRCAvatarDescriptor.AnimLayerType.Action),
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.FX, animatorController = controller } };
            descriptor.specialAnimationLayers = new[] { layer(VRCAvatarDescriptor.AnimLayerType.Sitting), layer(VRCAvatarDescriptor.AnimLayerType.TPose), layer(VRCAvatarDescriptor.AnimLayerType.IKPose) };
            var menu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            menu.controls.Add(new VRCExpressionsMenu.Control { name = "Clothes", type = VRCExpressionsMenu.Control.ControlType.Toggle,
                parameter = new VRCExpressionsMenu.Control.Parameter { name = "Clothes" } });
            menu.controls.Add(new VRCExpressionsMenu.Control { name = "Gesture", type = VRCExpressionsMenu.Control.ControlType.Toggle,
                parameter = new VRCExpressionsMenu.Control.Parameter { name = "Gesture" } });
            AssetDatabase.CreateAsset(menu, fixture + "/menu.asset");
            descriptor.customExpressions = true; descriptor.expressionsMenu = menu;

            var boneRoot = new GameObject("Hair"); boneRoot.transform.SetParent(root.transform);
            var boneChild = new GameObject("HairChild"); boneChild.transform.SetParent(boneRoot.transform); boneChild.transform.localPosition = Vector3.up;
            var boneLeaf = new GameObject("HairLeaf"); boneLeaf.transform.SetParent(boneChild.transform); boneLeaf.transform.localPosition = Vector3.up;
            // Disabled wardrobe under an active PhysBone chain is not a bone; a bare disabled bone is.
            var hat = new GameObject("Hat"); hat.transform.SetParent(boneChild.transform);
            hat.AddComponent<MeshFilter>().sharedMesh = mesh; hat.AddComponent<MeshRenderer>(); hat.SetActive(false);
            var spare = new GameObject("SpareBone"); spare.transform.SetParent(boneLeaf.transform); spare.SetActive(false);
            var ignored = new GameObject("Ignored"); ignored.transform.SetParent(boneRoot.transform); ignored.SetActive(false);
            var physBone = boneRoot.AddComponent<VRCPhysBone>(); physBone.rootTransform = boneRoot.transform;
            physBone.ignoreTransforms.Add(ignored.transform);
            // The worn hair mesh is skinned to the chain, so its PhysBone stays.
            Skinned("HairMesh", root.transform, boneChild.transform, true);
            // Ears of a removed outfit: their chain moves only the deleted mesh, so the PhysBone goes.
            var earBone = new GameObject("EarBone"); earBone.transform.SetParent(root.transform);
            Skinned("Ears", root.transform, earBone.transform, false);
            var earPhysBone = earBone.AddComponent<VRCPhysBone>();
            // A chain that never moved a mesh (remote/lock gadgets) and one with a parameter are kept.
            var gadget = new GameObject("Gadget"); gadget.transform.SetParent(root.transform);
            gadget.AddComponent<VRCPhysBone>();
            var tailBone = new GameObject("TailBone"); tailBone.transform.SetParent(root.transform);
            Skinned("Tail", root.transform, tailBone.transform, false);
            tailBone.AddComponent<VRCPhysBone>().parameter = "Tail";
            var collider = root.AddComponent<VRCPhysBoneCollider>();
            physBone.colliders.Clear();
            physBone.colliders.Add(collider); physBone.colliders.Add(null); physBone.colliders.Add(collider);
            Type furyType = FindType("VF.Model.VRCFury");
            if (furyType == null) throw new Exception("This integration fixture also requires VRCFury.");
            Component toggle = root.AddComponent(furyType);
            object toggleContent = Activator.CreateInstance(FindType("VF.Model.Feature.Toggle"), true);
            object action = Activator.CreateInstance(FindType("VF.Model.StateAction.ObjectToggleAction"), true);
            action.GetType().GetField("obj").SetValue(action, wardrobe);
            object toggleState = toggleContent.GetType().GetField("state").GetValue(toggleContent);
            ((System.Collections.IList)toggleState.GetType().GetField("actions").GetValue(toggleState)).Add(action);
            furyType.GetField("content").SetValue(toggle, toggleContent);
            // A toggle whose only target is a deleted non-renderer object must not survive with a missing target.
            var effect = new GameObject("Effect"); effect.transform.SetParent(root.transform); effect.SetActive(false);
            Component effectToggle = root.AddComponent(furyType);
            object effectContent = Activator.CreateInstance(FindType("VF.Model.Feature.Toggle"), true);
            object effectAction = Activator.CreateInstance(FindType("VF.Model.StateAction.ObjectToggleAction"), true);
            effectAction.GetType().GetField("obj").SetValue(effectAction, effect);
            object effectState = effectContent.GetType().GetField("state").GetValue(effectContent);
            ((System.Collections.IList)effectState.GetType().GetField("actions").GetValue(effectState)).Add(effectAction);
            furyType.GetField("content").SetValue(effectToggle, effectContent);
            // Body with shrink keys: the worn shirt's shrink is baked, the removed jacket's is not.
            var bodyMesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 } };
            foreach (string shape in new[] { "Shrink", "ShrinkJ", "Smile" }) bodyMesh.AddBlendShapeFrame(shape, 100, new Vector3[3], null, null);
            var body = new GameObject("Body"); body.transform.SetParent(root.transform);
            var bodyRenderer = body.AddComponent<SkinnedMeshRenderer>(); bodyRenderer.sharedMesh = bodyMesh;
            ((System.Collections.IList)toggleState.GetType().GetField("actions").GetValue(toggleState)).Add(ShapeAction("Shrink"));
            var jacketMaterial = new Material(Shader.Find("Standard"));
            AssetDatabase.CreateAsset(jacketMaterial, fixture + "/JacketMat.mat");
            var jacket = new GameObject("Jacket"); jacket.transform.SetParent(root.transform);
            jacket.AddComponent<MeshFilter>().sharedMesh = mesh; jacket.AddComponent<MeshRenderer>().sharedMaterial = jacketMaterial; jacket.SetActive(false);
            AddToggle(root, furyType, ObjectAction(jacket), ShapeAction("ShrinkJ"));
            AddToggle(root, furyType, ShapeAction("Smile"));
            Component sps = root.AddComponent(furyType);
            furyType.GetField("content").SetValue(sps, Activator.CreateInstance(FindType("VF.Model.Feature.SpsOptions"), true));
            if (!BSLKClubSdk.TryRead(root, out var before, out var reason)) throw new Exception("SDK stats unavailable: " + reason);
            Debug.Log("SDK BEFORE: collisions=" + before.collisions + " triangles=" + before.triangles);
            var result = BSLKClubOptimizer.Create(root, new BSLKClubOptimizer.Options { optimizeTextures = false });
            if (!BSLKClubSdk.TryRead(result.avatar, out var after, out reason)) throw new Exception("SDK stats after copy unavailable: " + reason);
            if ((string)pipelineType.GetField("blueprintId").GetValue(result.avatar.GetComponent(pipelineType)) != "" ||
                (string)pipelineType.GetField("blueprintId").GetValue(pipeline) != "avtr_00000000-0000-0000-0000-000000000000")
                throw new Exception("Club copy must not keep the source blueprint ID; the source must keep it");
            Debug.Log("PASS: Club copy uploads as a new avatar (blueprint ID reset, source unchanged)");
            if (result.avatar.transform.Find("EarBone").GetComponent<VRCPhysBone>() != null || earPhysBone == null ||
                result.avatar.transform.Find("Gadget").GetComponent<VRCPhysBone>() == null || result.avatar.transform.Find("TailBone").GetComponent<VRCPhysBone>() == null)
                throw new Exception("Orphan PhysBone of removed clothing kept, a used one dropped, or the source changed");
            Debug.Log("PASS: PhysBone of removed clothing is dropped; worn, gadget and parameter chains stay");
            var copiedBone = result.avatar.transform.Find("Hair").GetComponent<VRCPhysBone>();
            if (copiedBone.colliders.Count != 1 || physBone.colliders.Count != 3) throw new Exception("PhysBone cleanup/isolation failed");
            if (copiedBone.ignoreTransforms.Count != 0 || physBone.ignoreTransforms.Count != 1) throw new Exception("Missing ignoreTransforms entry left behind");
            var copiedBody = result.avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Mesh copiedBodyMesh = copiedBody.sharedMesh;
            // The worn shirt keeps its toggle (and its Shrink key for VRCFury); ShrinkJ belonged only to the removed jacket.
            if (copiedBodyMesh.GetBlendShapeIndex("Shrink") < 0 || copiedBodyMesh.GetBlendShapeIndex("ShrinkJ") >= 0 ||
                copiedBody.GetBlendShapeWeight(copiedBodyMesh.GetBlendShapeIndex("Smile")) != 0 ||
                bodyRenderer.GetBlendShapeWeight(0) != 0 || bodyMesh.blendShapeCount != 3 || result.avatar.transform.Find("Jacket") != null)
                throw new Exception("Worn outfit shape lost, or the removed jacket's shape kept/applied");
            var keptToggles = result.avatar.GetComponents(furyType);
            var shirtToggle = keptToggles.Select(t => new SerializedObject(t)).FirstOrDefault(t => t.FindProperty("content.state.actions").arraySize == 2);
            if (shirtToggle == null || !shirtToggle.FindProperty("content.defaultOn").boolValue)
                throw new Exception("Toggle of worn clothing must stay in the menu, intact and ON by default");
            if (Directory.GetFiles(result.folder, "JacketMat*").Length != 0) throw new Exception("Material of deleted jacket left in result");
            if (result.avatar.GetComponents(furyType).Length != 2 || root.GetComponents(furyType).Length != 5)
                throw new Exception("VRCFury clothing/SPS cleanup or source isolation failed");
            if (result.avatar.transform.Find("Hair/HairChild/Hat") != null || result.avatar.transform.Find("Hair/Ignored") != null ||
                result.avatar.transform.Find("Hair/HairChild/HairLeaf/SpareBone") == null || root.transform.Find("Hair/HairChild/Hat") == null)
                throw new Exception("PhysBone chain protection kept disabled wardrobe or dropped a bare bone: " + string.Join(", ",
                    result.avatar.GetComponentsInChildren<Transform>(true).Select(t => AnimationUtility.CalculateTransformPath(t, result.avatar.transform))));
            if (Directory.GetFiles(result.folder, "*Icon.png").Length != 0 || BSLKClubOptimizer.Textures(result.avatar).Count != 0)
                throw new Exception("Script icons were copied or counted as avatar textures");
            var copiedMenu = result.avatar.GetComponent<VRCAvatarDescriptor>().expressionsMenu;
            if (copiedMenu == menu || menu.controls.Count != 2 || copiedMenu.controls.Count != 1 || copiedMenu.controls[0].name != "Gesture")
                throw new Exception("Expression menu cleanup/isolation failed: " + copiedMenu.controls.Count);
            Debug.Log("SDK AFTER: collisions=" + after.collisions + " triangles=" + after.triangles);

            // Collision plan: the suggestion picks the chain, and only the club copy loses its colliders.
            var plan = BSLKClubInsights.PhysBones(root);
            var suggested = BSLKClubInsights.Suggest(plan, 0);
            if (!suggested.Contains("Hair#0") || plan.First(e => e.key == "Hair#0").colliders != 1) throw new Exception("PhysBone collision plan failed");
            var stripOptions = new BSLKClubOptimizer.Options { optimizeTextures = false };
            stripOptions.stripColliders.UnionWith(suggested);
            var stripped = BSLKClubOptimizer.Create(root, stripOptions);
            if (stripped.avatar.transform.Find("Hair").GetComponent<VRCPhysBone>().colliders.Count != 0 || physBone.colliders.Count != 3)
                throw new Exception("Selected PhysBone colliders were not stripped from the copy only");

            // Build check: VRCFury processes a temporary clone; the result itself keeps its components.
            int roots = root.scene.rootCount;
            if (!BSLKClubSdk.TryAnalyzeBuilt(result.avatar, out string built, out string buildReason)) throw new Exception("Build check failed: " + buildReason);
            if (!built.Contains("ПОСЛЕ СБОРКИ") || result.avatar.GetComponents(furyType).Length != 2 || root.scene.rootCount != roots)
                throw new Exception("Build check changed the result or left a clone behind");
            Debug.Log("BUILD CHECK:\n" + built);
            Object.DestroyImmediate(stripped.avatar);

            // Over the collision limit the shortest colliding chain loses its colliders automatically.
            var strict = BSLKClubOptimizer.Create(root, new BSLKClubOptimizer.Options { optimizeTextures = false, compareViews = false, limits = new BSLKClubLimits { collisions = 0 } });
            if (strict.avatar.transform.Find("Hair").GetComponent<VRCPhysBone>().colliders.Count != 0 || physBone.colliders.Count != 3 ||
                !File.ReadAllText(strict.folder + "/Report.txt").Contains("Отключены коллизии"))
                throw new Exception("Automatic collision limit did not strip the copy's colliders");
            Debug.Log("PASS: Over the collision limit, colliders of the shortest chain are dropped automatically and reported");
            Object.DestroyImmediate(strict.avatar);

            // Build plugins first: VRCFury bakes on the copy, and a plugin's in-memory controller is saved into the result.
            var marker = new GameObject(InMemoryController.Marker); marker.transform.SetParent(root.transform);
            var baked = BSLKClubOptimizer.Create(root, new BSLKClubOptimizer.Options { optimizeTextures = false, compareViews = false, bake = BSLKClubOptimizer.BakeMode.Always });
            Object.DestroyImmediate(marker);
            var fx = baked.avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers.First(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController;
            string[] outside = AssetDatabase.GetDependencies(baked.folder + "/Club.prefab", true)
                .Where(path => path.StartsWith("Packages/com.vrcfury.temp", StringComparison.Ordinal) || path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith(baked.folder + "/", StringComparison.Ordinal)).ToArray();
            if (baked.avatar.GetComponents(furyType).Length != 0 || root.GetComponents(furyType).Length != 5 || fx == null ||
                !AssetDatabase.GetAssetPath(fx).StartsWith(baked.folder + "/", StringComparison.Ordinal) || fx.layers.All(l => l.name != InMemoryController.Layer) || outside.Length != 0)
                throw new Exception("Bake failed: VRCFury left, generated controller not persisted, or outside references: " + string.Join(", ", outside));
            var generatedState = fx.layers.First(l => l.name == InMemoryController.Layer).stateMachine.states[0].state;
            if (!EditorUtility.IsPersistent(generatedState) || !(generatedState.motion is AnimationClip generatedClip) || !EditorUtility.IsPersistent(generatedClip))
                throw new Exception("Generated state machine or clip was not saved with the controller");
            Debug.Log("PASS: Build plugins run on the copy first; generated in-memory controller saved into the result, no temp references");
            Object.DestroyImmediate(baked.avatar);
            Debug.Log("BSLK SDK REGRESSION PASSED: real SDK stats, PhysBone links, chain and collision plan, menu cleanup, VRCFury toggles/SPS/missing targets, script icons, build check, source isolation");
            File.WriteAllText("sdk-test-results.txt", "PASSED: SDK integration, PhysBone, expression menus, VRCFury toggles/SPS");
            Object.DestroyImmediate(root); Object.DestroyImmediate(result.avatar);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            File.WriteAllText("sdk-test-results.txt", "FAILED: " + e);
            EditorApplication.Exit(1);
        }
    }

    private static object ObjectAction(GameObject target)
    {
        object action = Activator.CreateInstance(FindType("VF.Model.StateAction.ObjectToggleAction"), true);
        action.GetType().GetField("obj").SetValue(action, target);
        return action;
    }

    private static object ShapeAction(string shape)
    {
        object action = Activator.CreateInstance(FindType("VF.Model.StateAction.BlendShapeAction"), true);
        action.GetType().GetField("blendShape").SetValue(action, shape);
        return action;
    }

    private static Component AddToggle(GameObject root, Type furyType, params object[] actions)
    {
        Component toggle = root.AddComponent(furyType);
        object content = Activator.CreateInstance(FindType("VF.Model.Feature.Toggle"), true);
        object state = content.GetType().GetField("state").GetValue(content);
        foreach (object action in actions) ((System.Collections.IList)state.GetType().GetField("actions").GetValue(state)).Add(action);
        furyType.GetField("content").SetValue(toggle, content);
        return toggle;
    }

    // A one-triangle mesh fully weighted to a single bone.
    private static SkinnedMeshRenderer Skinned(string name, Transform parent, Transform bone, bool active)
    {
        var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 } };
        mesh.boneWeights = new[] { new BoneWeight { weight0 = 1 }, new BoneWeight { weight0 = 1 }, new BoneWeight { weight0 = 1 } };
        mesh.bindposes = new[] { bone.worldToLocalMatrix * parent.localToWorldMatrix };
        var gameObject = new GameObject(name);
        gameObject.transform.SetParent(parent);
        var renderer = gameObject.AddComponent<SkinnedMeshRenderer>();
        renderer.sharedMesh = mesh;
        renderer.bones = new[] { bone };
        renderer.sharedMaterial = new Material(Shader.Find("Standard"));
        gameObject.SetActive(active);
        return renderer;
    }

    private static Type FindType(string name)
    {
        return AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null);
    }
}

// A stand-in for NDMF-style plugins that leave their output in memory: on avatars with the marker it
// replaces the FX controller with a controller that exists only in memory.
public class InMemoryController : VRC.SDKBase.Editor.BuildPipeline.IVRCSDKPreprocessAvatarCallback
{
    public const string Marker = "InMemoryControllerMarker", Layer = "Generated";
    public int callbackOrder { get { return 100; } }

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        Transform marker = avatar.transform.Find(Marker);
        if (marker == null) return true;
        var controller = new AnimatorController { name = "GeneratedFX" };
        controller.AddLayer(Layer);
        var clip = new AnimationClip { name = "GeneratedClip" };
        AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(Marker, typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1, 1));
        controller.layers[0].stateMachine.AddState("On").motion = clip;
        var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
        var layers = descriptor.baseAnimationLayers;
        for (int i = 0; i < layers.Length; i++)
            if (layers[i].type == VRCAvatarDescriptor.AnimLayerType.FX) { layers[i].animatorController = controller; layers[i].isDefault = false; }
        descriptor.baseAnimationLayers = layers;
        return true;
    }
}
