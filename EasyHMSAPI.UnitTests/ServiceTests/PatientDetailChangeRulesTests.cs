using System;
using EasyHMSAPI.Application.Services;
using NUnit.Framework;
using static EasyHMSAPI.Application.Services.PatientDetailChangeRules;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    [TestFixture]
    public class PatientDetailChangeRulesTests
    {
        private static readonly DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

        [TestCase("Arav", "Aarav", NameChange.Spelling)]
        [TestCase("Sunitha Devi", "Sunita Devi", NameChange.Spelling)]
        [TestCase("Ravi Kumar", "Ravi kumar", NameChange.None)]
        [TestCase("Ravi  Kumar", "ravi kumar.", NameChange.None)]
        [TestCase("Md Arif", "Mohammad Arif", NameChange.ShortOrFullForm)]
        [TestCase("Mohd Arif", "Muhammad Arif", NameChange.ShortOrFullForm)]
        [TestCase("Ravi Kr Singh", "Ravi Kumar Singh", NameChange.ShortOrFullForm)]
        [TestCase("R K Sharma", "Ramesh Kumar Sharma", NameChange.Initials)]
        [TestCase("R. K. Sharma", "Ramesh Kumar Sharma", NameChange.Initials)]
        [TestCase("RK Sharma", "Ramesh Kumar Sharma", NameChange.Initials)]
        [TestCase("Ramesh Kumar Sharma", "R K Sharma", NameChange.Initials)]
        public void Name_SmallCorrections_AreNotMajor(string oldName, string newName, NameChange expected)
            => Assert.That(ClassifyName(oldName, newName, false), Is.EqualTo(expected));

        [TestCase("Ravi", "Ravi Kumar", NameChange.WordsChanged)]               // a surname added
        [TestCase("Ravi Kumar Singh", "Ravi Singh", NameChange.WordsChanged)]   // a middle name dropped
        [TestCase("Kumar Ravi", "Ravi Kumar", NameChange.WordsChanged)]         // the same words in another order
        [TestCase("Mr Ravi Kumar", "Ravi Kumar", NameChange.Spelling)]          // a title added or dropped
        [TestCase("Smt Sunita Devi", "Sunita Devi", NameChange.Spelling)]
        [TestCase("Ameet", "Amit", NameChange.WordsChanged)]                    // sound-alike spelling
        [TestCase("Poonam Sharma", "Punam Sharma", NameChange.WordsChanged)]
        public void Name_AddedDroppedReorderedOrSoundAlike_AreNotMajor(string oldName, string newName, NameChange expected)
            => Assert.That(ClassifyName(oldName, newName, false), Is.EqualTo(expected));

        [TestCase("Ravi Kumar", "Ravi Sharma")]     // another surname is another person
        [TestCase("Anita Devi", "Sunita Devi")]
        [TestCase("Md Arif", "Md Asif")]            // the other part of the name differs (a consonant replaced)
        [TestCase("R K Sharma", "Suresh Sharma")]
        [TestCase("Ravi Kumar", "Sunita Devi")]
        [TestCase("Aarav", "Riya")]
        [TestCase("Ravi Kumar Singh", "Ravi Kumar Sinha")]  // two words re-spelled is not tried; one consonant swap is major
        public void Name_OtherPeople_AreMajor(string oldName, string newName)
            => Assert.That(ClassifyName(oldName, newName, false), Is.EqualTo(NameChange.Major));

        [Test]
        public void Name_Newborn_BabyOf_ToARealName_IsAllowedUnderOneYear()
        {
            Assert.That(ClassifyName("Baby of Sunita", "Anaya", true), Is.EqualTo(NameChange.Newborn));
            Assert.That(ClassifyName("B/O Sunita", "Anaya Devi", true), Is.EqualTo(NameChange.Newborn));
        }

        [Test]
        public void Name_Newborn_SameChangeAtOneYearOrMore_IsMajor()
            => Assert.That(ClassifyName("Baby of Sunita", "Anaya", false), Is.EqualTo(NameChange.Major));

        [Test]
        public void Name_BlankNewName_IsNotAChange()
            => Assert.That(ClassifyName("Ravi", "  ", false), Is.EqualTo(NameChange.None));

        // ---- age ----

        [Test]
        public void Age_SameAsRecorded_IsNeverAChange_EvenYearsLater()
        {
            var recorded = Now.AddYears(-8);
            Assert.That(AgeChanged(30, "Y", 30, "Y"), Is.False);
            Assert.That(AgeOutsideLimit(30, "Y", recorded, 30, "Y", Now), Is.False);
        }

        [TestCase(8, 13, false)]   // 5 years: allowed
        [TestCase(8, 14, true)]    // 6 years: outside
        [TestCase(8, 3, false)]
        [TestCase(8, 2, true)]
        [TestCase(8, 67, true)]    // the case the user tried on Dev
        public void Age_Years_LimitIsFiveYears(int oldAge, int newAge, bool outside)
            => Assert.That(AgeOutsideLimit((short)oldAge, "Y", Now, (short)newAge, "Y", Now), Is.EqualTo(outside));

        [Test]
        public void Age_ExpectedAgeGrowsWithTime_SoTheRecordedNumberStillCounts()
        {
            // Recorded as 30 eight years ago: expected 38. A correction to 33 is 5 years from expected: allowed.
            Assert.That(AgeOutsideLimit(30, "Y", Now.AddYears(-8), 35, "Y", Now), Is.False);
            Assert.That(AgeOutsideLimit(30, "Y", Now.AddYears(-8), 45, "Y", Now), Is.True);
        }

        [TestCase(3, "M", 5, "M", false)]  // 2 months
        [TestCase(3, "M", 6, "M", true)]
        [TestCase(10, "D", 2, "M", false)] // newborn 10 days -> 2 months
        [TestCase(6, "M", 1, "Y", true)]   // 6 months -> 12 months is 6 months apart
        public void Age_Babies_LimitIsTwoMonths(int oldAge, string oldUnit, int newAge, string newUnit, bool outside)
            => Assert.That(AgeOutsideLimit((short)oldAge, oldUnit, Now, (short)newAge, newUnit, Now), Is.EqualTo(outside));

        // ---- gender ----

        [TestCase("Male", "Female", true)]
        [TestCase("male", "Male", false)]
        [TestCase("M", "Male", false)]
        [TestCase("Male", "Other", true)]
        [TestCase("Male", null, false)]
        public void Gender(string? oldSex, string? newSex, bool changed)
            => Assert.That(SexChanged(oldSex, newSex), Is.EqualTo(changed));

        // ---- the whole decision ----

        [Test]
        public void Evaluate_TheDevCase_NameAgeAndGender_IsThreeMajorChanges()
        {
            var e = Evaluate("demo p 1", 8, "Y", "Male", "9000000010", Now, "patient named changed", 67, "Y", "Female", "9000000010", Now);
            Assert.That(e.MajorCount, Is.EqualTo(3));
            Assert.That(e.MajorFields, Is.EquivalentTo(new[] { "name", "age", "gender" }));
        }

        [Test]
        public void Evaluate_SpellingFix_IsZeroMajorChanges_ButIsLogged()
        {
            var e = Evaluate("Arav", 5, "Y", "Male", "9000000010", Now, "Aarav", 5, "Y", "Male", "9000000010", Now);
            Assert.That(e.MajorCount, Is.EqualTo(0));
            Assert.That(e.AnyLoggedChange, Is.True);
        }

        [Test]
        public void Evaluate_NothingChanged_LogsNothing()
        {
            var e = Evaluate("Ravi", 30, "Y", "Male", "9000000010", Now, "Ravi", 30, "Y", "Male", "9000000010", Now);
            Assert.That(e.AnyLoggedChange, Is.False);
            Assert.That(e.MajorCount, Is.EqualTo(0));
        }

        [Test]
        public void Evaluate_OnlyTheMobileChanged_IsLoggedButNotMajor()
        {
            var e = Evaluate("Ravi", 30, "Y", "Male", "9000000010", Now, "Ravi", 30, "Y", "Male", "9000000011", Now);
            Assert.That(e.MobileChanged, Is.True);
            Assert.That(e.MajorCount, Is.EqualTo(0));
        }

        [Test]
        public void Evaluate_NewbornGetsAName_AndGenderChanges_IsOneMajorChange()
        {
            var e = Evaluate("Baby of Sunita", 10, "D", "Male", "9000000010", Now, "Anaya", 10, "D", "Female", "9000000010", Now);
            Assert.That(e.Name, Is.EqualTo(NameChange.Newborn));
            Assert.That(e.MajorCount, Is.EqualTo(1));
        }
    }
}
