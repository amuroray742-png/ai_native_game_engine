using System;

namespace AiNative.Save.Storage
{
    /// <summary>单档案的空间策略。默认每十次普通提交维护一次，手动备份未设期限时永久保护。</summary>
    public sealed class StoragePolicy
    {
        public int MaintenanceInterval { get; }
        public long MaximumBytes { get; }
        public long BackupBytes { get; }
        public TimeSpan? BackupRetention { get; }
        public long ReserveBytes { get; }

        public StoragePolicy(int maintenanceInterval = 10, long maximumBytes = long.MaxValue,
            long backupBytes = long.MaxValue, TimeSpan? backupRetention = null, long reserveBytes = 0)
        {
            if (maintenanceInterval < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maintenanceInterval));
            }
            if (maximumBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            }
            if (backupBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(backupBytes));
            }
            if (backupRetention <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(backupRetention));
            }
            if (reserveBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(reserveBytes));
            }
            MaintenanceInterval = maintenanceInterval;
            MaximumBytes = maximumBytes;
            BackupBytes = backupBytes;
            BackupRetention = backupRetention;
            ReserveBytes = reserveBytes;
        }
    }
}
