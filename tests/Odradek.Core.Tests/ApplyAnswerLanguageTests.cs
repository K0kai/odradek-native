using Odradek.Core.Apply;
using Odradek.Core.Engines;

namespace Odradek.Core.Tests;

/// <summary>Vaga 2396 (BEON.tech): a pergunta em inglês foi respondida em português porque o contexto do candidato está em português.</summary>
public class ApplyAnswerLanguageTests
{
    [Theory]
    [InlineData("Have you worked on a production React Native app with TypeScript? If so, have you traced bugs from the screen through the API to the database?", "en")]
    [InlineData("Do you use AI coding agents or LLMs (e.g. Claude Code, Cursor) daily? Which ones, for what tasks, and how do you validate their output?", "en")]
    [InlineData("How many years of experience do you have building production backends with PHP and Laravel?", "en")]
    [InlineData("Você já trabalhou com React Native em produção? Como você rastreia bugs?", "pt")]
    [InlineData("Por que você quer trabalhar aqui?", "pt")]
    [InlineData("Descreva sua experiência com APIs", "pt")]
    [InlineData("Cidade", "")]
    [InlineData("Nome", "")]
    [InlineData("LinkedIn", "")]
    public void QuestionLanguageFollowsTheQuestionText(string question, string expected) =>
        Assert.Equal(expected, Assistant.QuestionLanguage(question));

    [Fact]
    public void FreeTextQuestionInEnglishAsksForEnglish()
    {
        const string label = "Have you worked on a production React Native app with TypeScript? If so, have you traced bugs from the screen through the API to the database?";
        var prompt = ApplyAnswers.BuildQuestion(new PageElement("f0e1", "textarea", label), label, "Vaga: Full Stack Engineer");
        Assert.Contains("write the whole answer in English", prompt);
    }

    [Fact]
    public void JobDescriptionLanguageDoesNotDecide()
    {
        const string label = "Você já trabalhou com Laravel em produção?";
        var prompt = ApplyAnswers.BuildQuestion(new PageElement("f0e1", "textarea", label), label, "Job: Full Stack Engineer\nYou'll have the opportunity to shape and scale a credit platform trusted by the members");
        Assert.Contains("Brazilian Portuguese", prompt);
        Assert.DoesNotContain("write the whole answer in English", prompt);
    }

    [Fact]
    public void ChoiceFieldsKeepTheirOptionsWithoutALanguageRule()
    {
        const string label = "What is your English level?";
        var prompt = ApplyAnswers.BuildQuestion(new PageElement("f0e1", "select", label, Options: ["Fluente", "Avançado"]), label, "Job: X");
        Assert.Contains("copied verbatim", prompt);
        Assert.DoesNotContain("write the whole answer in", prompt);
    }
}
