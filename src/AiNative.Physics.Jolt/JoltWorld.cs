using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace AiNative.Physics.Jolt
{
    internal sealed class JoltWorld : IPhysicsWorld
    {
        private readonly WorldHandle _handle;
        private readonly int _workerThreads;
        private readonly BodyRegistry _bodies;
        // 世界串行使用。只复用原生读回缓冲区，发布的观察和接触历史仍独立。
        private JoltNative.BodyView[] _bodyBuffer = Array.Empty<JoltNative.BodyView>();
        private JoltNative.Contact[] _contactBuffer = new JoltNative.Contact[1];
        private bool _faulted;

        internal JoltWorld(WorldHandle handle, int workerThreads, BodyRegistry bodies)
        {
            _handle = handle;
            _workerThreads = workerThreads;
            _bodies = bodies;
        }

        public void Add(BodyDefinition definition) => AddBody(definition, null);
        internal void AddRestored(BodyEntry entry) => AddBody(entry.Definition, entry.BodyId);

        internal void AddPredictionBody(ObservedBody body)
        {
            Add(new BodyDefinition(body.Id, body.Shape, body.Motion, body.Size, body.Position, body.Rotation,
                body.Mass, body.Friction, body.Restitution));
            if (body.Dynamic)
            {
                JoltNative.Check(JoltNative.aj_prediction_motion(_handle, _bodies.Find(body.Id).BodyId,
                    body.Velocity, body.AngularVelocity, body.Active ? 1 : 0));
            }
        }

        private void AddBody(BodyDefinition definition, uint? restoredId)
        {
            EnsureAvailable();
            if (definition == null)
            {
                throw new ArgumentNullException(nameof(definition));
            }
            var native = new JoltNative.Definition
            {
                Shape = (int)definition.Shape,
                Motion = (int)definition.Motion,
                Size = definition.Size,
                Position = definition.Position,
                Rotation = definition.Rotation,
                Mass = definition.Mass,
                Friction = definition.Friction,
                Restitution = definition.Restitution
            };
            // 先预留托管存储，原生新增失败时由原生层回收其资源。
            BodyEntry entry = _bodies.Reserve(definition, restoredId);
            try
            {
                JoltNative.Check(JoltNative.aj_add(_handle, entry.BodyId, in native));
            }
            catch
            {
                _bodies.CancelReservation(entry);
                throw;
            }
        }

        public void Remove(ulong id)
        {
            EnsureAvailable();
            BodyEntry entry = _bodies.Find(id);
            JoltNative.Check(JoltNative.aj_remove(_handle, entry.BodyId));
            _bodies.Remove(entry);
        }

        public void ApplyImpulse(ulong id, Vector3 impulse)
        {
            EnsureAvailable();
            if (!BodyDefinition.Finite(impulse))
            {
                throw new ArgumentException("冲量必须有限。");
            }
            BodyEntry entry = _bodies.Find(id);
            if (!entry.Definition.Dynamic)
            {
                throw new InvalidOperationException("Static body cannot receive impulse.");
            }
            JoltNative.Check(JoltNative.aj_impulse(_handle, entry.BodyId, impulse));
        }

        public IReadOnlyList<ObservedBody> GetBodies()
        {
            EnsureAvailable();
            if (_bodyBuffer.Length < _bodies.Count)
            {
                _bodyBuffer = new JoltNative.BodyView[Math.Max(_bodies.Count, _bodyBuffer.Length * 2)];
            }
            JoltNative.Check(JoltNative.aj_bodies(_handle, _bodyBuffer, _bodyBuffer.Length, out int count));
            if (count != _bodies.Count)
            {
                throw new InvalidOperationException("Native body count differs from managed ownership.");
            }
            var result = new ObservedBody[count];
            for (int index = 0; index < count; index++)
            {
                JoltNative.BodyView body = _bodyBuffer[index];
                BodyDefinition definition = _bodies.Find(_bodies.EntityFor(body.BodyId)).Definition;
                if (definition.Dynamic != (body.Dynamic != 0))
                {
                    throw new InvalidOperationException("Native motion type differs from registered definition.");
                }
                result[index] = new ObservedBody(definition, body.Position, body.Rotation,
                    body.Velocity, body.AngularVelocity, body.Active != 0);
            }
            Array.Sort(result, (first, second) => first.Id.CompareTo(second.Id));
            return Array.AsReadOnly(result);
        }

        public IReadOnlyList<PhysicsContact> Step(float seconds)
        {
            EnsureAvailable();
            if (!BodyDefinition.Finite(seconds) || seconds <= 0 || seconds > 1)
            {
                throw new InvalidOperationException("Invalid step duration.");
            }
            try
            {
                JoltNative.Check(JoltNative.aj_step(_handle, seconds));
                JoltNative.Check(JoltNative.aj_contacts(_handle, null, 0, out int count));
                if (_contactBuffer.Length < count)
                {
                    _contactBuffer = new JoltNative.Contact[count];
                }
                // 即使为空，也以非空地址完成原生消费。
                JoltNative.Check(JoltNative.aj_contacts(_handle, _contactBuffer, _contactBuffer.Length, out _));
                IReadOnlyList<PhysicsContact> contacts = count == 0
                    ? Array.Empty<PhysicsContact>() : ConvertContacts(_contactBuffer, count);
                _bodies.CompleteStep();
                return contacts;
            }
            catch
            {
                // 物理更新或事件消费失败前，原生状态可能已经改变。
                _faulted = true;
                throw;
            }
        }

        private IReadOnlyList<PhysicsContact> ConvertContacts(JoltNative.Contact[] contacts, int count)
        {
            // 原生工作线程的回调顺序可变。按稳定实体和形状标识归一并排序，再交给玩法结算。
            var ordered = new SortedSet<(ulong First, ulong Second, uint FirstShape, uint SecondShape, int Kind)>();
            for (int index = 0; index < count; index++)
            {
                JoltNative.Contact contact = contacts[index];
                ulong first = _bodies.EntityFor(contact.First), second = _bodies.EntityFor(contact.Second);
                uint firstShape = contact.FirstShape, secondShape = contact.SecondShape;
                if (second < first)
                {
                    (first, second) = (second, first);
                    (firstShape, secondShape) = (secondShape, firstShape);
                }
                ordered.Add((first, second, firstShape, secondShape, contact.Kind));
            }
            return Array.AsReadOnly(ordered.Select(contact => new PhysicsContact(contact.First, contact.Second,
                contact.FirstShape, contact.SecondShape, contact.Kind == 1)).ToArray());
        }

        public PhysicsSnapshot Capture()
        {
            EnsureAvailable();
            if (_bodies.HasRetiredBodies)
            {
                throw new InvalidOperationException("Advance removed bodies before saving.");
            }
            JoltNative.Check(JoltNative.aj_capture_state(_handle, null, 0, out int length));
            var nativeState = new byte[length];
            JoltNative.Check(JoltNative.aj_capture_state(_handle, nativeState, nativeState.Length, out _));
            return PhysicsSnapshotCodec.Write(_bodies, _workerThreads, nativeState);
        }

        internal void RestoreInternalState(byte[] nativeState)
        {
            EnsureAvailable();
            try
            {
                JoltNative.Check(JoltNative.aj_restore_state(_handle, nativeState, nativeState.Length));
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        private void EnsureAvailable()
        {
            if (_handle.IsClosed || _handle.IsInvalid)
            {
                throw new ObjectDisposedException(nameof(JoltWorld));
            }
            if (_faulted)
            {
                throw new InvalidOperationException("Physics world is faulted; dispose it before continuing.");
            }
        }

        public void Dispose() => _handle.Dispose();
    }
}
