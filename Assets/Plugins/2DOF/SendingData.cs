using System.IO.MemoryMappedFiles;
using System.Threading;

namespace _2DOF
{
    /// <summary>
    /// Этот класс используется для отправки данных
    /// </summary>
    public sealed class SendingData
    {
        /// <summary>
        /// Время ожидания между отправками данных.
        /// В миллисекундах.
        /// </summary>
        public const int WAIT_TIME = 20;

        /// <summary>
        /// Данные телеметрии объекта.
        /// </summary>
        public readonly ObjectTelemetryData ObjectTelemetryData = new();

        private readonly string _mapName;
        public SendingData(string mapName = "2DOFMemoryDataGrabber") => _mapName = mapName;
        private Thread _thread;

        /// <summary>
        /// Запуск отправки данных.
        /// </summary>
        public void SendingStart()
        {
            _thread = new Thread(HandlerData);
            _thread.Start();
        }

        /// <summary>
        /// Остановка отправки данных.
        /// </summary>
        public void SendingStop()
        {
            _thread?.Abort();
        }

        private void HandlerData()
        {
            using var memoryMappedFile = MemoryMappedFile.CreateOrOpen(_mapName, 6 * sizeof(double));

            while (true)
            {
                using var accessor = memoryMappedFile.CreateViewAccessor();

                accessor.WriteArray(0, ObjectTelemetryData.DataArray, 0, 6);

                Thread.Sleep(WAIT_TIME);
            }
        }
    }
}