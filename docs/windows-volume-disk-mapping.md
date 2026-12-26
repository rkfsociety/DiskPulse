# Windows: связь тома с накопителями

Сервис `WindowsVolumeDiskMappingService` используется в отдельной вкладке «Накопители» DiskPulse. Он **не подключён к очистке и не запускается
при старте приложения**. Запуск производится по кнопке «Проверить накопители» на карточке локального тома,
передав полученный от Windows стабильный логический идентификатор формата
`\\?\Volume{GUID}\` (обычная буква диска и произвольный путь не принимаются).

## Контракт

- `VolumeId` — нормализованный GUID тома, `Disks` — все уникальные номера
  устройств, которые Windows вернула в extents. Номер `PhysicalDriveN` не является
  постоянной аппаратной идентичностью. RAID, Storage Spaces и виртуальные диски
  могут скрывать реальные накопители за контроллером.
- `Mapped` — карта устройств и модель/шина доступны; `Partial` — extents известны,
  но отдельные сведения не получены. `Unavailable` / `Unsupported` /
  `InvalidVolumeId` отображаются как недоступность, а не как пустой список
  физических дисков. `Issue` позволяет локализовать причину без вывода сырого
  исключения или аппаратных идентификаторов.
- `Vendor`, `Model`, `Bus` — только параметры полученного от Windows
  STORAGE_DEVICE_DESCRIPTOR. `MediaKind` сейчас не определяется; NVMe, SATA,
  USB — интерфейсы, не доказательство типа носителя.
- Не запрашиваются SMART, ключи, содержимое файлов, сектора, права администратора;
  серийные номера и raw descriptor не извлекаются, временный буфер очищается.
- Запрашиваются не более 256 extents, 64 уникальных дисков и 64 КиБ на descriptor.
  Превышение лимита либо повреждённый или изменившийся набор extents считается
  недоступным. Публикуемый результат проверяется повторным чтением карты.
- `ReadAsync` выполняет запросы вне UI-потока; режим ошибок потока исключает системный диалог о пустом носителе. Отмена проверяется между
  синхронными запросами ОС; вызывающий код не должен обещать мгновенную отмену
  зависшего драйвера. Не повторять запросы бесконтрольно: кешировать результат
  в рамках текущего списка томов, инвалидировать при отключении/подключении.

## Документация Win32

Реализация использует исключительно запросы метаданных с нулевым доступом
CreateFileW и два DeviceIoControl:

- [Открытие дескрипторов устройств (CreateFileW)](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew)
- [IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_volume_get_volume_disk_extents)
- [VOLUME_DISK_EXTENTS](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-volume_disk_extents)
- [IOCTL_STORAGE_QUERY_PROPERTY](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_storage_query_property)
- [STORAGE_DEVICE_DESCRIPTOR](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-storage_device_descriptor)
- [STORAGE_BUS_TYPE](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddstor/ne-ntddstor-storage_bus_type)

Регрессии `WindowsVolumeDiskMappingTests` используют синтетические буферы и
подставной источник. Нативное чтение с реального накопителя в этих тестах не
выполняется.
