#pragma once
#include <joltc.h>
#include <Jolt/Jolt.h>
#include <Jolt/Physics/StateRecorder.h>

// 内部 C++ 扩展与 joltc 编译在同一翻译单元内。
// joltc 不透明结构的布局仅在该单元内使用。
JPH_JobSystem *AJ_CreateSingleThreadedJobs();
JPH_PhysicsSystem *AJ_CreatePhysicsSystem(const JPH_PhysicsSystemSettings &settings);
void AJ_Shutdown();
void AJ_SaveState(JPH_PhysicsSystem *system, JPH::StateRecorder &recorder);
bool AJ_RestoreState(JPH_PhysicsSystem *system, JPH::StateRecorder &recorder);
