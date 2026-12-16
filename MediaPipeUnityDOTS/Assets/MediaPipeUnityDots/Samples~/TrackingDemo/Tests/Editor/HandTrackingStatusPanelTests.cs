using System.IO;
using System.Reflection;
using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Tracking;
using MediaPipeUnityDots.Sample.HandTracking.Scripts;
using NUnit.Framework;
using Unity.Entities;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MediaPipeUnityDots.Tests.EditMode
{
    public sealed class HandTrackingStatusPanelTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        [Test]
        public void Labels_TrackHandChangesRebindingAndReset()
        {
            var previousWorld = World.DefaultGameObjectInjectionWorld;
            using var world = new World(nameof(HandTrackingStatusPanelTests));
            var go = new GameObject(nameof(HandTrackingStatusPanelTests));
            go.SetActive(false);
            var window = AttachedPanelTestWindow.Open();
            try
            {
                World.DefaultGameObjectInjectionWorld = world;
                var manager = world.EntityManager;
                var entity = HandTrackingSingletonUtil.GetOrCreateSingleton(manager);
                var panel = go.AddComponent<HandTrackingStatusPanel>();
                var type = typeof(HandTrackingStatusPanel);
                type.GetField("_adapter", PrivateInstance).SetValue(panel, go.AddComponent<HandTrackingAdapter>());
                var update = type.GetMethod("LateUpdate", PrivateInstance);
                var reload = type.GetMethod("OnUIReload", PrivateInstance);
                var script = AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(panel));
                var demo = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(script)));
                var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{demo}/UI/Source/StatusPanel.uxml");
                var root = window.rootVisualElement;

                void Rebind()
                {
                    root.Clear();
                    tree.CloneTree(root);
                    reload.Invoke(panel, new object[] { null, root, 1 });
                    update.Invoke(panel, null);
                }

                string Text(string key) => root.Q<Label>($"{key}-label").text;

                Rebind();
                Assert.AreEqual("hands: -", Text("hand"));
                var status = new HandTrackingStatus { IsValid = true, HandCount = 2, FrameCount = 3, TimestampUs = 44 };
                status.HandednessList.Add(0);
                status.HandednessList.Add(1);
                status.ScoreList.Add(0.754f);
                status.ScoreList.Add(0.5f);
                manager.GetBuffer<LandmarkElement>(entity).Add(default(LandmarkElement));

                void Show(string expected)
                {
                    manager.SetComponentData(entity, status);
                    update.Invoke(panel, null);
                    Assert.AreEqual(expected, Text("hand"));
                }

                Show("hands: Left 0.75 | Right 0.50");
                status.HandednessList[1] = 0;
                Show("hands: Left 0.75 | Left 0.50");
                status.ScoreList[0] = 0.751f;
                Show("hands: Left 0.75 | Left 0.50");
                status.ScoreList[0] = 0.756f;
                Show("hands: Left 0.76 | Left 0.50");
                status.HandCount = 1;
                Show("hands: Left 0.76");

                Rebind();
                Assert.AreEqual("hands: Left 0.76", Text("hand"));
                Assert.AreEqual("state: tracking", Text("state"));
                Assert.AreEqual("frame: 3", Text("frame"));
                Assert.AreEqual("timestamp: 44 us", Text("timestamp"));
                Assert.AreEqual("points: 1", Text("confidence"));

                status.HandCount = 0;
                Show("hands: -");
                status.HandCount = 1;
                Show("hands: Left 0.76");
                HandTrackingSingletonUtil.WriteResetEmptyState(manager, entity);
                update.Invoke(panel, null);
                Assert.AreEqual("hands: -", Text("hand"));
                Assert.AreEqual("state: idle", Text("state"));
                Assert.AreEqual("frame: 0", Text("frame"));
                Assert.AreEqual("timestamp: 0 us", Text("timestamp"));
                Assert.AreEqual("points: 0", Text("confidence"));
            }
            finally
            {
                World.DefaultGameObjectInjectionWorld = previousWorld;
                window.Close();
                Object.DestroyImmediate(go);
            }
        }
    }
}
