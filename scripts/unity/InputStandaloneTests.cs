using AiNative.Input;
using AiNative.Unity.Input;
using NUnit.Framework;
using UnityEngine.InputSystem;

namespace InputAcceptance
{
    public sealed class InputStandaloneTests : InputTestFixture
    {
        [Test]
        public void KeyboardPressIsSampledWithoutUnityCore()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            var jump = new ButtonAction("jump");
            var document = new InputDocument
            {
                SchemaVersion = 1,
                Actions = new[]
                {
                    new ActionDefinition { Id = "jump", Symbol = "Jump", Kind = "Button", Context = "Gameplay" }
                },
                Bindings = new[]
                {
                    new BindingDefinition { ActionId = "jump", BindingId = "jump.key", Device = "Keyboard", Control = "Space" }
                }
            };
            using var devices = new DeviceInput(new InputProfiles(document).Effective, new InputActionKey[] { jump });
            Press(keyboard.spaceKey);
            Assert.That(devices.Sample().WasPressed(jump), Is.True);
            Release(keyboard.spaceKey);
            Assert.That(devices.Sample().Read(jump).Held, Is.False);
        }
    }
}
