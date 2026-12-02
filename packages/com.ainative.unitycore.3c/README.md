# First-person 3C
Register FirstPersonModule at the composition root and resolve IFirstPersonControls. Each player owns its pose. Supply a normalized movement axis, elapsed seconds, logical-pixel drag, and the scene's collision predicate. The module returns horizontal displacement and yaw/pitch in Unity coordinates. The game owns input permissions, geometry and authoritative network state.
