using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;

namespace SA
{
    internal sealed class SharedRigBones
    {
        readonly EntityManager manager;
        readonly EntityQuery rigs;
        readonly EntityQuery changedBones;
        readonly EntityQuery changedGroups;
        readonly bool shaped;
        readonly Dictionary<Entity, Entity> owners = new Dictionary<Entity, Entity>();
        readonly HashSet<Entity> linked = new HashSet<Entity>();
        int orderVersion = -1;
        NativeParallelHashSet<Entity> serial = new NativeParallelHashSet<Entity>(0, Allocator.Persistent);

        public NativeParallelHashSet<Entity>.ReadOnly Serial => serial.AsReadOnly();
        public bool HasSerialRigs { get; private set; }

        public SharedRigBones(SystemBase system, bool shaped)
        {
            manager = system.EntityManager;
            this.shaped = shaped;
            rigs = new EntityQueryBuilder(Allocator.Temp).WithAll<Rig, BoneEntity>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities).Build(manager);
            changedBones = new EntityQueryBuilder(Allocator.Temp).WithAll<Rig, BoneEntity>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities).Build(system);
            changedBones.SetChangedVersionFilter(ComponentType.ReadOnly<BoneEntity>());
            changedGroups = new EntityQueryBuilder(Allocator.Temp).WithAll<Rig, BoneEntity, LinkedEntityGroup>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities).Build(system);
            changedGroups.SetChangedVersionFilter(ComponentType.ReadOnly<LinkedEntityGroup>());
        }

        public void Refresh()
        {
            var version = manager.GetComponentOrderVersion<BoneEntity>();
            if (version == orderVersion && changedBones.IsEmpty && changedGroups.IsEmpty)
                return;
            orderVersion = version;
            serial.Clear();
            owners.Clear();
            using var entities = rigs.ToEntityArray(Allocator.Temp);
            if (serial.Capacity < entities.Length)
                serial.Capacity = entities.Length;
            foreach (var rig in entities)
            {
                var timeline = IsTimeline(rig);
                if (timeline)
                {
                    linked.Clear();
                    linked.Add(rig);
                    if (manager.HasBuffer<LinkedEntityGroup>(rig))
                        foreach (var link in manager.GetBuffer<LinkedEntityGroup>(rig, true))
                            linked.Add(link.Value);
                }
                foreach (var bone in manager.GetBuffer<BoneEntity>(rig, true))
                {
                    if (bone.Value == Entity.Null)
                        continue;
                    if (timeline && !linked.Contains(bone.Value))
                        serial.Add(rig);
                    if (owners.TryAdd(bone.Value, rig))
                        continue;
                    var owner = owners[bone.Value];
                    if (owner == rig)
                        continue;
                    if (timeline)
                        serial.Add(rig);
                    if (IsTimeline(owner))
                        serial.Add(owner);
                }
            }
            HasSerialRigs = !serial.IsEmpty;
        }

        bool IsTimeline(Entity rig) =>
            manager.HasComponent<SharedTimeline>(rig) && manager.HasComponent<ShapeDriven>(rig) == shaped;

        public void Dispose()
        {
            serial.Dispose();
            rigs.Dispose();
        }
    }
}
