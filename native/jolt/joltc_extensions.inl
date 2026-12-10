// 在固定版本的 joltc.cpp 之后包含，补充其 C API 缺少的能力。
#include "joltc_extensions.h"
#include <Jolt/Core/JobSystemSingleThreaded.h>
#include <memory>

void AJ_Shutdown()
{
    // joltc 移除最后一个世界后仍保留注册表容量。
    // 应在分配器和基础设施关闭前释放。
    {
        decltype(s_PhysicsSystems) empty;
        s_PhysicsSystems.swap(empty);
    }
    JPH_Shutdown();
}

JPH_PhysicsSystem *AJ_CreatePhysicsSystem(const JPH_PhysicsSystemSettings &settings)
{
    // 固定版本的 C 构造函数在 Init 和登记之间使用裸 new。
    // 候选对象成功前保持私有，失败时过滤器仍由调用方持有。
    auto system = std::make_unique<JPH_PhysicsSystem>();
    auto physics = std::make_unique<JPH::PhysicsSystem>();
    auto *layers = reinterpret_cast<JPH::BroadPhaseLayerInterface *>(settings.broadPhaseLayerInterface);
    auto *pairs = reinterpret_cast<JPH::ObjectLayerPairFilter *>(settings.objectLayerPairFilter);
    auto *broad = reinterpret_cast<JPH::ObjectVsBroadPhaseLayerFilter *>(settings.objectVsBroadPhaseLayerFilter);
    physics->Init(settings.maxBodies, settings.numBodyMutexes, settings.maxBodyPairs,
        settings.maxContactConstraints, *layers, *broad, *pairs);
    s_PhysicsSystems[physics.get()] = system.get();
    system->broadPhaseLayerInterface = layers;
    system->objectLayerPairFilter = pairs;
    system->objectVsBroadPhaseLayerFilter = broad;
    system->physicsSystem = physics.release();
    return system.release();
}

JPH_JobSystem *AJ_CreateSingleThreadedJobs()
{
    return reinterpret_cast<JPH_JobSystem *>(new JPH::JobSystemSingleThreaded(2048));
}

void AJ_SaveState(JPH_PhysicsSystem *system, JPH::StateRecorder &recorder)
{
    system->physicsSystem->SaveState(recorder);
}

bool AJ_RestoreState(JPH_PhysicsSystem *system, JPH::StateRecorder &recorder)
{
    return system->physicsSystem->RestoreState(recorder);
}
