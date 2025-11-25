using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Threading;
using System.IO;
using System.Text.Json;

namespace IpFinder
{
    class Program
    {
        private static CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        private static ApplicationSettings _settings;

        static async Task Main(string[] args)
        {
            // Загрузка конфигурации
            LoadConfiguration();

            Console.WriteLine("Поиск устройств в сети");
            Console.WriteLine("======================");
            Console.WriteLine($"Устройство 1: {_settings.FirstDevice.Name}");
            Console.WriteLine($"URL шаблон: {_settings.FirstDevice.RequestUrl}");
            Console.WriteLine();
            Console.WriteLine($"Устройство 2: {_settings.SecondDevice.Name}");
            Console.WriteLine($"URL шаблон: {_settings.SecondDevice.RequestUrl}");
            Console.WriteLine("=======================================================================");

            // Получаем локальный IP-адрес для определения подсети
            string localIp = GetLocalIpAddress();
            Console.WriteLine($"Ваш локальный IP: {localIp}");

            if (string.IsNullOrEmpty(localIp))
            {
                Console.WriteLine("Не удалось определить локальный IP-адрес");
                return;
            }

            // Определяем подсеть для сканирования
            string subnet = GetSubnet(localIp);
            Console.WriteLine($"Сканируем подсеть: {subnet}*");
            Console.WriteLine("Для остановки нажмите любую клавишу...");
            Console.WriteLine();

            // Задача для отслеживания нажатия клавиши
            var keyPressTask = Task.Run(() =>
            {
                Console.ReadKey(true);
                Console.WriteLine("\nОстановка сканирования...");
                _cancellationTokenSource.Cancel();
            });

            // Сканируем подсеть для обоих устройств
            var foundDevices = await ScanSubnet(subnet);

            Console.WriteLine();
            Console.WriteLine("РЕЗУЛЬТАТЫ ПОИСКА:");
            Console.WriteLine("=================");

            if (foundDevices.Count > 0)
            {
                foreach (var device in foundDevices)
                {
                    Console.WriteLine($"Найдено устройство: {device.IpAddress}");
                    Console.WriteLine($"Тип: {device.DeviceName}");
                    Console.WriteLine($"Статус: {device.StatusCode}");
                    //if (!string.IsNullOrEmpty(device.Response))
                    //{
                    //    Console.WriteLine($"  Ответ: {device.Response}");
                    //}
                    Console.WriteLine();
                }
            }
            else
            {
                Console.WriteLine("Устройства не найдены");
            }

            Console.WriteLine("Сканирование завершено. Нажмите любую клавишу для выхода...");
            Console.ReadKey();
        }

        static void LoadConfiguration()
        {
            try
            {
                string configFile = "appsettings.json";
                if (File.Exists(configFile))
                {
                    string json = File.ReadAllText(configFile);
                    var config = JsonSerializer.Deserialize<ConfigRoot>(json);
                    _settings = config.ApplicationSettings;
                    Console.WriteLine("Конфигурация загружена успешно");
                }
                else
                {
                    throw new FileNotFoundException("Файл appsettings.json не найден");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Ошибка загрузки конфигурации: {ex.Message}");
                Console.WriteLine("Используются настройки по умолчанию");

            }
        }

        static string GetLocalIpAddress()
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    return ip.ToString();
                }
            }
            return null;
        }

        static string GetSubnet(string ipAddress)
        {
            string[] parts = ipAddress.Split('.');
            if (parts.Length == 4)
            {
                return $"{parts[0]}.{parts[1]}.{parts[2]}.";
            }
            return ipAddress;
        }

        static async Task<List<DeviceInfo>> ScanSubnet(string subnet)
        {
            var foundDevices = new List<DeviceInfo>();
            var tasks = new List<Task>();

            Console.WriteLine("Сканирование...");

            // Сканируем адреса от 1 до 254 в подсети
            for (int i = 1; i <= 254; i++)
            {
                if (_cancellationTokenSource.Token.IsCancellationRequested)
                {
                    break;
                }

                string ip = $"{subnet}{i}";

                // Выводим текущий проверяемый IP
                Console.WriteLine($"Проверяем: {ip}");

                tasks.Add(Task.Run(async () =>
                {
                    // Проверяем оба устройства для этого IP
                    var device1 = await CheckDevice(ip, _settings.FirstDevice);
                    var device2 = await CheckDevice(ip, _settings.SecondDevice);

                    if (device1 != null)
                    {
                        lock (foundDevices)
                        {
                            foundDevices.Add(device1);
                        }
                        Console.WriteLine($"НАЙДЕНО: {ip} ({_settings.FirstDevice.Name}, Статус: {device1.StatusCode})");
                    }

                    if (device2 != null)
                    {
                        lock (foundDevices)
                        {
                            foundDevices.Add(device2);
                        }
                        Console.WriteLine($"НАЙДЕНО: {ip} ({_settings.SecondDevice.Name}, Статус: {device2.StatusCode})");
                    }

                    // Останавливаем сканирование если нашли хотя бы одно устройство
                    if ((device1 != null || device2 != null) && !_cancellationTokenSource.Token.IsCancellationRequested)
                    {
                        Console.WriteLine("Устройство найдено! Останавливаем сканирование...");
                        _cancellationTokenSource.Cancel();
                    }

                }, _cancellationTokenSource.Token));

                // Ограничиваем количество одновременных запросов
                if (tasks.Count >= _settings.ScanSettings.MaxConcurrentTasks)
                {
                    await Task.WhenAny(tasks);
                    tasks.RemoveAll(t => t.IsCompleted);
                }

                // Небольшая задержка чтобы не перегружать сеть
                await Task.Delay(_settings.ScanSettings.ScanDelayMs);
            }

            // Ожидаем завершения всех оставшихся задач
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
                // Ожидаем, что сканирование будет отменено
            }

            return foundDevices;
        }

        static async Task<DeviceInfo> CheckDevice(string ipAddress, DeviceConfig deviceConfig)
        {
            try
            {
                using (var client = new HttpClient())
                {
                    // Устанавливаем таймаут из настроек
                    client.Timeout = TimeSpan.FromSeconds(_settings.ScanSettings.TimeoutSeconds);

                    // Используем URL из настроек, подставляя IP-адрес
                    string url = string.Format(deviceConfig.RequestUrl, ipAddress);
                    var response = await client.GetAsync(url, _cancellationTokenSource.Token);

                    // Считаем успехом: 2xx (успешные) и 401 (Unauthorized) статусы
                    if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        string content = await response.Content.ReadAsStringAsync();
                        return new DeviceInfo
                        {
                            IpAddress = ipAddress,
                            DeviceName = deviceConfig.Name,
                            StatusCode = (int)response.StatusCode,
                            Response = content.Trim()
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Запрос был отменен - это нормально
            }
            catch (Exception)
            {
                // Игнорируем другие ошибки (устройство не доступно или не отвечает)
            }

            return null;
        }
    }

    public class DeviceInfo
    {
        public string IpAddress { get; set; }
        public string DeviceName { get; set; }
        public int StatusCode { get; set; }
        public string Response { get; set; }
    }

    public class ApplicationSettings
    {
        public DeviceConfig FirstDevice { get; set; }
        public DeviceConfig SecondDevice { get; set; }
        public ScanConfig ScanSettings { get; set; }
    }

    public class DeviceConfig
    {
        public string RequestUrl { get; set; }
        public string Name { get; set; }
    }

    public class ScanConfig
    {
        public int TimeoutSeconds { get; set; } = 2;
        public int MaxConcurrentTasks { get; set; } = 15;
        public int ScanDelayMs { get; set; } = 10;
    }

    public class ConfigRoot
    {
        public ApplicationSettings ApplicationSettings { get; set; }
    }
}