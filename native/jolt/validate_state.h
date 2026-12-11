// 此处匹配固定版本 Jolt 5.6.0 的单精度刚体 SaveState 布局。
// 在 Jolt 修改候选世界前校验所有数量、引用和有限数值。
// 部分状态、关节和软体均不在支持范围内。
template<class T> T ReadValue(Reader &reader)
{
    T value {};
    reader.Read(value);
    return value;
}

void ReadFinite(Reader &reader, uint32_t count)
{
    for (uint32_t index = 0; index < count; ++index)
        Require(std::isfinite(ReadValue<float>(reader)), "Non-finite internal physics state");
}

void ValidateJoltState(Reader reader, const World &world)
{
    Require(ReadValue<uint8_t>(reader) == uint8_t(EStateRecorderState::All), "Complete Jolt state required");
    float delta = ReadValue<float>(reader);
    Require(std::isfinite(delta) && delta >= 0 && delta <= 1, "Invalid previous physics step");
    const float gravity[] = { 0, -9.81f, 0 };
    for (float value : gravity) Require(ReadValue<float>(reader) == value, "Physics gravity mismatch");
    Require(ReadValue<uint32_t>(reader) == world.bodies.size(), "Internal body count mismatch");
    std::map<uint32_t, bool> definitions;
    auto *interface = JPH_PhysicsSystem_GetBodyInterface(world.system.get());
    for (uint32_t id : world.bodies)
        definitions.emplace(id, JPH_BodyInterface_GetMotionType(interface, id) == JPH_MotionType_Dynamic);
    std::set<uint32_t> seenBodies;
    for (size_t index = 0; index < world.bodies.size(); ++index)
    {
        uint32_t id = ReadValue<uint32_t>(reader);
        auto body = definitions.find(id);
        Require(body != definitions.end() && seenBodies.insert(id).second, "Invalid internal body identity");
        uint8_t active = ReadValue<uint8_t>(reader);
        Require(active <= 1 && (body->second || active == 0), "Invalid body activation");
        ReadFinite(reader, 3);
        Quat rotation;
        reader.Read(rotation);
        Require(rotation.IsNormalized(), "Invalid internal rotation");
        if (body->second)
        {
            // 线速度和角速度、力和力矩、三个休眠球及休眠计时器。
            ReadFinite(reader, 25);
            Require(ReadValue<uint8_t>(reader) == 1, "Unsupported sleeping configuration");
        }
    }
    uint32_t pairCount = ReadValue<uint32_t>(reader), manifoldTotal = 0;
    Require(pairCount <= 4096, "Too many cached body pairs");
    std::set<std::pair<uint32_t, uint32_t>> seenPairs;
    // Spheres and boxes both have a single subshape, including in the CCD cache.
    std::set<std::pair<uint32_t, uint32_t>> manifoldPairs;
    for (uint32_t index = 0; index < pairCount; ++index)
    {
        uint32_t first = ReadValue<uint32_t>(reader), second = ReadValue<uint32_t>(reader);
        Require(first != second && definitions.count(first) && definitions.count(second)
            && seenPairs.emplace(std::min(first, second), std::max(first, second)).second, "Invalid cached body pair");
        Require(definitions.at(first) || definitions.at(second), "Static bodies cannot contact each other");
        ReadFinite(reader, 6);
        uint32_t count = ReadValue<uint32_t>(reader);
        Require(count <= 4096 - manifoldTotal, "Too many cached manifolds");
        manifoldTotal += count;
        std::set<std::pair<uint32_t, uint32_t>> seenShapes;
        for (uint32_t manifold = 0; manifold < count; ++manifold)
        {
            SubShapeIDPair pair;
            reader.Read(pair);
            Require(pair.GetBody1ID().GetIndexAndSequenceNumber() == first
                && pair.GetBody2ID().GetIndexAndSequenceNumber() == second
                && pair.GetSubShapeID1().GetValue() == 0xffffffff && pair.GetSubShapeID2().GetValue() == 0xffffffff
                && seenShapes.emplace(pair.GetSubShapeID1().GetValue(), pair.GetSubShapeID2().GetValue()).second,
                "Invalid cached subshape pair");
            manifoldPairs.emplace(std::min(first, second), std::max(first, second));
            uint16_t points = ReadValue<uint16_t>(reader);
            Require(points <= 4, "Too many cached contact points");
            ReadFinite(reader, 6 + 7 * points);
        }
    }
    uint32_t ccdCount = ReadValue<uint32_t>(reader);
    Require(ccdCount <= 4096 - manifoldTotal, "Too many cached CCD manifolds");
    for (uint32_t index = 0; index < ccdCount; ++index)
    {
        auto pair = ReadValue<SubShapeIDPair>(reader);
        uint32_t a = pair.GetBody1ID().GetIndexAndSequenceNumber();
        uint32_t b = pair.GetBody2ID().GetIndexAndSequenceNumber();
        Require(a < b && definitions.count(a) && definitions.count(b)
            && pair.GetSubShapeID1().GetValue() == 0xffffffff && pair.GetSubShapeID2().GetValue() == 0xffffffff
            && manifoldPairs.emplace(a, b).second, "Invalid cached CCD pair");
        Require((definitions.at(a) && JPH_BodyInterface_GetMotionQuality(interface, a) == JPH_MotionQuality_LinearCast)
            || (definitions.at(b) && JPH_BodyInterface_GetMotionQuality(interface, b) == JPH_MotionQuality_LinearCast),
            "Cached CCD pair needs a continuous body");
    }
    Require(ReadValue<uint32_t>(reader) == 0 && reader.IsEOF(), "Constraints or trailing physics state are unsupported");
}
