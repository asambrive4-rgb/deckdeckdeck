// 역할: 프로그램 시작 시 수행된 데이터 정리 및 이전 작업의 상태 기록을 단일 키 조회로 빠르게 관리합니다.
using System.Globalization;
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

public sealed class StartupMaintenanceStateRepository : IStartupMaintenanceStateRepository
{
    private const string KeyPrefix = "startupMaintenance.";

    private readonly SettingEntryRepository _entryRepository;

    public StartupMaintenanceStateRepository(AppDbContextFactory dbContextFactory)
    {
        _entryRepository = new SettingEntryRepository(dbContextFactory);
    }

    public int GetCompletedVersion(string maintenanceKey)
    {
        var value = _entryRepository.TryGetValue(GetSettingKey(maintenanceKey));
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
            ? version
            : 0;
    }

    public void SetCompletedVersion(string maintenanceKey, int version)
    {
        _entryRepository.Upsert(
            GetSettingKey(maintenanceKey),
            version.ToString(CultureInfo.InvariantCulture));
    }

    private static string GetSettingKey(string maintenanceKey) =>
        $"{KeyPrefix}{maintenanceKey}";
}
