using Scanbox.Api.Models;

namespace Scanbox.Api.Services;

public interface ISchoolDataStore
{
    IReadOnlyList<SchoolSubject> Subjects { get; }
    ClassSchedule? GetSchedule(string className);
}

public sealed class InMemorySchoolDataStore : ISchoolDataStore
{    
    private readonly IReadOnlyList<SchoolSubject> _subjects =
    [
        new(1, "Русский язык", "Russian"),
        new(2, "Литература", "Literature"),
        new(3, "Алгебра", "Algebra"),
        new(4, "Геометрия", "Geometry"),
        new(5, "Английский язык", "English"),
        new(6, "Информатика", "Computer Science"),
        new(7, "История", "History"),
        new(8, "География", "Geography"),
        new(9, "Биология", "Biology"),
        new(10, "Физика", "Physics"),
        new(11, "Химия", "Chemistry"),
        new(12, "Музыка", "Music"),
        new(13, "Физическая культура", "Physical Education"),
        new(14, "Вероятность и статистика", "Probability and Statistics"),
        new(15, "Право", "Law"),
        new(16, "Экономика", "Economics")
    ]; 

    private readonly IReadOnlyDictionary<string, ClassSchedule> _schedules =
        new Dictionary<string, ClassSchedule>(StringComparer.OrdinalIgnoreCase)
        {
            ["8А"] = new(
                "8А",
                [
                    new(1, "Понедельник", [new(1, 3), new(2, 1), new(3, 5), new(4, 7), new(5, 8), new(6, 14)]),
                    new(2, "Вторник", [new(1, 4), new(2, 2), new(3, 5), new(4, 9), new(5, 10), new(6, 13)]),
                    new(3, "Среда", [new(1, 1), new(2, 3), new(3, 6), new(4, 11), new(5, 2), new(6, 14)]),
                    new(4, "Четверг", [new(1, 4), new(2, 5), new(3, 7), new(4, 9), new(5, 12), new(6, 15)]),
                    new(5, "Пятница", [new(1, 3), new(2, 1), new(3, 8), new(4, 10), new(5, 6), new(6, 14)])
                ]),
            ["8Б"] = new(
                "8Б",
                [
                    new(1, "Понедельник", [new(1, 1), new(2, 4), new(3, 5), new(4, 7), new(5, 8), new(6, 14)]),
                    new(2, "Вторник", [new(1, 3), new(2, 4), new(3, 2), new(4, 6), new(5, 10), new(6, 13)]),
                    new(3, "Среда", [new(1, 2), new(2, 1), new(3, 3), new(4, 9), new(5, 11), new(6, 14)]),
                    new(4, "Четверг", [new(1, 4), new(2, 5), new(3, 6), new(4, 8), new(5, 9), new(6, 15)]),
                    new(5, "Пятница", [new(1, 3), new(2, 2), new(3, 1), new(4, 10), new(5, 12), new(6, 14)])
                ]),
            ["8В"] = new(
                "8В",
                [
                    new(1, "Понедельник", [new(1, 10), new(2, 2), new(3, 3), new(4, 14)]),
                    new(2, "Вторник", [new(1, 7), new(2, 3), new(3, 4)]),
                    new(3, "Среда", [new(1, 1), new(2, 8), new(3, 5)]),
                    new(4, "Четверг", [new(1, 9), new(2, 6), new(3, 3), new(4, 4), new(5, 15)]),
                    new(5, "Пятница", [new(1, 7), new(2, 12), new(3, 11), new(4, 1), new(5, 16), new(6, 5)])                    
                ])
        };

    public IReadOnlyList<SchoolSubject> Subjects => _subjects;

    public ClassSchedule? GetSchedule(string className) =>
        _schedules.TryGetValue(className.Trim(), out var schedule) ? schedule : null;
}
